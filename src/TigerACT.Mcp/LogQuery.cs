using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TigerACT.ActRuntime;

namespace TigerACT.Mcp;

internal sealed class LogQuery(string logDirectory)
{
    public object Query(JsonElement args, bool anonymize, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var start = Time(args.GetProperty("start_time"));
        var end = Time(args.GetProperty("end_time"));
        if (end < start || end - start > TimeSpan.FromHours(1))
            throw new ArgumentException("Specify a time range of up to one hour.");

        var limit = args.TryGetProperty("limit", out var count) ? count.GetInt32() : 50;
        if (limit is < 1 or > 200) throw new ArgumentException("Invalid event limit.");
        var player = args.TryGetProperty("player", out var filter) ? filter.GetString() : null;
        var self = string.Equals(player, "self", StringComparison.OrdinalIgnoreCase);
        var kinds = args.TryGetProperty("kinds", out var value) ? ParseKinds(value) : null;
        var action = args.TryGetProperty("action", out var skill) ? skill.GetString() : null;
        var scan = new Scan(start, end, self ? ReviewLimit : limit, kinds, row =>
            (action is null || row.Action.Contains(action, StringComparison.OrdinalIgnoreCase)) &&
            (self || player is null || player.Equals(row.Source.Display(anonymize), StringComparison.OrdinalIgnoreCase) ||
                player.Equals(row.Target.Display(anonymize), StringComparison.OrdinalIgnoreCase)), token);
        scan.Run(new DirectoryInfo(logDirectory));
        var rows = scan.Rows.Where(row => !self || scan.IsSelf(row)).Take(limit + 1).ToArray();
        return new
        {
            files_scanned = scan.Files,
            scan_truncated = scan.Incomplete || self && scan.Overflow,
            has_more = rows.Length > limit || !self && scan.Overflow,
            events = rows.Take(limit).Select(row => row.Project(anonymize, scan.StatusNames)).ToArray(),
        };
    }

    private const int ReviewLimit = 65536;
    internal static readonly string[] Kinds = ["cast", "ability", "cancel_cast", "periodic", "death",
        "status_gain", "status_loss", "head_marker", "director", "targetable", "tether", "map_effect"];

    internal static string[] ParseKinds(JsonElement value) =>
        value.GetString()!.Split(',', StringSplitOptions.TrimEntries);

    internal (Event[] Events, bool Truncated) Review(DateTimeOffset start, DateTimeOffset end,
        string[] kinds, Func<Event, bool> accept, CancellationToken token)
    {
        var scan = new Scan(start, end, ReviewLimit, kinds, accept, token);
        scan.Run(new DirectoryInfo(logDirectory));
        return (scan.Rows.Reverse().ToArray(), scan.Incomplete || scan.Overflow);
    }

    private static DateTimeOffset Time(JsonElement value)
    {
        var text = value.GetString();
        if (text is null || text.Length < 17 || !(text.EndsWith('Z') || text[^6] is '+' or '-') ||
            !value.TryGetDateTimeOffset(out var time))
            throw new ArgumentException("Use ISO 8601 timestamps with a UTC offset or Z.");
        return time;
    }

    private sealed class Scan(DateTimeOffset start, DateTimeOffset end, int limit, string[]? kinds,
        Func<Event, bool> accept, CancellationToken token)
    {
        private const int MaxFiles = 16;
        private const int MaxEntries = 2048;
        private const int MaxLine = 16 * 1024;
        private const int BlockSize = 128 * 1024;
        private static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(30);
        private readonly byte[] buffer = new byte[BlockSize + MaxLine];
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly PriorityQueue<Event, (DateTimeOffset Time, int Order)> events = new();
        private int remaining = 64 * 1024 * 1024;
        private int lines;
        private int matches;
        private bool incomplete;

        private bool Exhausted => remaining <= 0 || lines >= 500_000 || elapsed.ElapsedMilliseconds >= 4000;

        internal int Files { get; private set; }
        internal bool Overflow => matches > limit;
        internal bool Incomplete => incomplete || Exhausted;
        internal IEnumerable<Event> Rows => events.UnorderedItems.OrderByDescending(i => i.Priority).Select(i => i.Element);
        internal Dictionary<uint, string> StatusNames { get; } = [];
        private readonly SortedList<DateTimeOffset, uint> primary = new();

        internal bool IsSelf(Event row)
        {
            if (primary.Count == 0) return false;
            var low = 0;
            var high = primary.Count;
            while (low + 1 < high)
            {
                var middle = (low + high) / 2;
                if (primary.Keys[middle] <= row.Time) low = middle;
                else high = middle;
            }
            var id = primary.Values[low];
            return id != 0 && (row.Source.Id == id || row.Target.Id == id);
        }

        internal void Run(DirectoryInfo directory)
        {
            var scanned = 0;
            QuerySettings.CheckDirectory(directory);
            if (directory.Exists)
            {
                var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
                var files = directory.EnumerateFiles("Network_*.log", options)
                    .TakeWhile(_ => !Exhausted).Where(InRange).Take(MaxEntries + 1).ToArray();
                incomplete = files.Length > MaxEntries;
                foreach (var file in files.OrderByDescending(file => file.LastWriteTimeUtc))
                {
                    if (scanned >= MaxFiles || Exhausted)
                    {
                        incomplete = true;
                        break;
                    }
                    token.ThrowIfCancellationRequested();
                    scanned++;
                    try
                    {
                        if (File.GetAttributes(file.FullName).HasFlag(FileAttributes.ReparsePoint)) continue;
                        using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
                        Read(input);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        incomplete = true;
                    }
                }
            }

            Files = scanned;
            incomplete |= Exhausted;
        }

        private bool InRange(FileInfo file)
        {
            token.ThrowIfCancellationRequested();
            // Daily and rotated logs use Network_<version>_<local date>[_session-...].log.
            var name = Path.GetFileNameWithoutExtension(file.Name).Split('_', 4);
            return name.Length < 3 ||
                   !DateTime.TryParseExact(name[2], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                   ((start.UtcDateTime.Date - day).Days <= 1 && (day - end.UtcDateTime.Date).Days <= 1);
        }

        // Seek near the end of the interval in long sessions, allowing for reordered packets.
        private long FindEnd(FileStream input)
        {
            long low = 0, high = input.Length;
            while (high - low > 4 * BlockSize && !Exhausted)
            {
                token.ThrowIfCancellationRequested();
                var middle = low + (high - low) / 2;
                var sample = buffer.AsSpan(0, Math.Min(MaxLine, remaining));
                input.Position = middle;
                input.ReadExactly(sample);
                remaining -= sample.Length;
                var split = sample.IndexOf((byte)'\n');
                if (split < 0 || !Timestamp(sample[(split + 1)..], out var at)) break;
                if (at - end > ClockSlack) high = middle;
                else low = middle;
            }
            return high;
        }

        private void Read(FileStream input)
        {
            var position = FindEnd(input);
            var discard = position < input.Length;
            var carry = 0;
            while (position > 0 && !Exhausted)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(position, Math.Min(BlockSize, remaining));
                position -= count;
                input.Position = position;
                var data = buffer.AsSpan(BlockSize - count, count + carry);
                input.ReadExactly(data[..count]);
                remaining -= count;

                // Scan newest first. Preserve a partial UTF-8 line for the preceding block.
                while (true)
                {
                    var split = data.LastIndexOf((byte)'\n');
                    if (split < 0 && position > 0) break;
                    var line = data[(split + 1)..];
                    if (line.Length > MaxLine) incomplete = true;
                    else if (!discard && line.Length > 0 && !Observe(line)) return;
                    discard = false;
                    if (split < 0 || lines >= 500_000 || elapsed.ElapsedMilliseconds >= 4000) return;
                    data = data[..split];
                }
                if (data.Length > MaxLine) incomplete = discard = true;
                carry = discard ? 0 : data.Length;
                if (carry > 0) data.CopyTo(buffer.AsSpan(BlockSize));
            }
        }

        private static bool Timestamp(ReadOnlySpan<byte> line, out DateTimeOffset time)
        {
            time = default;
            var prefix = line.IndexOf((byte)'|');
            if (prefix is < 1 or > 3) return false;
            var stamp = line[(prefix + 1)..];
            var length = stamp.IndexOf((byte)'|');
            return length is >= 16 and <= 40 && DateTimeOffset.TryParse(Encoding.UTF8.GetString(stamp[..length]),
                CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        }

        private bool Observe(ReadOnlySpan<byte> line)
        {
            lines++;
            if (line.StartsWith(Encoding.UTF8.Preamble)) line = line[Encoding.UTF8.Preamble.Length..];
            if (line.Length < 4 || line[0] is not ((byte)'0' or (byte)'2' or (byte)'3' or (byte)'4') ||
                !Timestamp(line, out var at)) return true;
            if (start - at > ClockSlack) return false;
            if (at < start || at > end) return true;
            var code = Encoding.ASCII.GetString(line[..line.IndexOf((byte)'|')]);
            var kind = code switch
            {
                "02" => "primary", "20" => "cast", "21" or "22" => "ability", "23" => "cancel_cast",
                "24" => "periodic", "25" => "death", "26" => "status_gain", "30" => "status_loss",
                "27" => "head_marker", "33" => "director", "34" => "targetable", "35" => "tether",
                "40" or "257" => "map_effect", _ => null,
            };
            if (kind is null || kinds != null && !kinds.Contains(kind) && code is not ("02" or "26" or "30"))
                return true;
            var fields = Encoding.UTF8.GetString(line).TrimEnd('\r').Split('|', 27);
            if (code == "02")
            {
                if (fields.Length > 2 && Hex(fields[2]))
                {
                    if (primary.Count < 1024) primary[at] = Id(fields[2]);
                    else incomplete = true;
                }
                return true;
            }
            var row = Decode(fields, kind);
            if (row is null) return true;
            if (code is "26" or "30" && StatusNames.Count < 4096)
                StatusNames.TryAdd(Id(row.Status!), row.Action);
            if (kinds != null && !kinds.Contains(kind) || !accept(row)) return true;
            matches++;
            var priority = (at, -lines);
            if (events.Count == limit && events.TryPeek(out _, out var oldest) && priority.CompareTo(oldest) <= 0)
                return true;
            if (events.Count == limit) events.Dequeue();
            row.Time = at;
            events.Enqueue(row, priority);
            return true;
        }
    }

    internal readonly record struct Actor(uint Id, string? Name)
    {
        internal bool Player => Id >> 24 == 0x10;
        internal bool Npc => Id >> 24 == 0x40;
        internal string? Display(bool anonymous) => string.IsNullOrEmpty(Name) ? null :
            anonymous && (!Npc || DataPrivacy.PrivateLabel(Name)) ? DataPrivacy.Alias(Name) : Name;
    }

    internal sealed record Event(string Kind, Actor Source, Actor Target, string Action = "",
        long Damage = 0, long Healing = 0, long SelfHealing = 0, long Counter = 0,
        bool Critical = false, bool Direct = false, long? Hp = null, long? MaxHp = null,
        string? Status = null, double? Seconds = null, uint? Stacks = null,
        string? Code = null, string? Instance = null, string? Location = null)
    {
        internal DateTimeOffset Time { get; set; }

        internal Dictionary<string, object?> Project(bool anonymous, Dictionary<uint, string>? names = null)
        {
            var data = new Dictionary<string, object?>
            {
                ["timestamp"] = Time, ["kind"] = Kind, ["action"] = Action,
                ["source"] = Source.Display(anonymous), ["target"] = Target.Display(anonymous),
                ["source_is_player"] = Source.Player, ["target_is_player"] = Target.Player,
                ["damage"] = Damage, ["healing"] = Healing, ["self_healing"] = SelfHealing,
            };
            if (Status != null) data["status_id"] = Status;
            if (Hp != null) data["hp_after"] = Hp;
            if (MaxHp != null) data["max_hp"] = MaxHp;
            switch (Kind)
            {
                case "ability":
                    data["critical"] = Critical;
                    data["direct_hit"] = Direct;
                    data["counter_damage"] = Counter;
                    break;
                case "periodic":
                    data["status_name"] = names?.GetValueOrDefault(Id(Status!)) ?? Action;
                    break;
                case "cast": data["cast_seconds"] = Seconds; break;
                case "status_gain": case "status_loss":
                    data["duration_seconds"] = Seconds;
                    data["stacks"] = Stacks;
                    break;
                case "head_marker": data["marker_id"] = Code; break;
                case "director":
                    data["instance_id"] = Instance;
                    data["command"] = Code;
                    break;
                case "targetable": data["targetable"] = Id(Code!) != 0; break;
                case "tether": data["tether_id"] = Code; break;
                case "map_effect":
                    data["flags"] = Code;
                    data["location"] = Location;
                    break;
            }
            return data;
        }
    }

    internal static uint Id(string value) => uint.TryParse(value, NumberStyles.AllowHexSpecifier,
        CultureInfo.InvariantCulture, out var id) ? id : 0;
    private static bool Hex(string value) => value.Length is > 0 and <= 8 &&
        uint.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);
    private static double? Duration(string text) => double.TryParse(text, NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) ? seconds : null;
    private static long? Hp(string text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture,
        out var hp) ? hp : null;

    private static Event? Decode(string[] f, string kind)
    {
        Actor At(int i) => new(Id(f[i]), f[i].Length == 8 && f[i].Equals(f[i + 1], StringComparison.OrdinalIgnoreCase)
            ? null : f[i + 1]);
        Event? row = f[0] switch
        {
            "20" when f.Length >= 9 && Hex(f[2]) && Hex(f[4]) && Hex(f[6])
                => new(kind, At(2), At(6), f[5], Seconds: Duration(f[8])),
            "21" or "22" when f.Length >= 10 && Hex(f[2]) && Hex(f[4]) && Hex(f[6]) => Ability(f, At(2), At(6)),
            "23" when f.Length >= 6 && Hex(f[2]) && Hex(f[4]) => new(kind, At(2), default, f[5]),
            "24" when f.Length >= 18 && Hex(f[2]) && f[4] is "DoT" or "HoT" &&
                      Hex(f[5]) && Hex(f[6]) && (Id(f[5]) == 0 || f.Length >= 19 && Hex(f[17]))
                => new(kind, Id(f[5]) == 0 ? default : At(17), At(2), f[4],
                    f[4] == "DoT" ? Id(f[6]) : 0, f[4] == "HoT" ? Id(f[6]) : 0,
                    Hp: Hp(f[7]), MaxHp: Hp(f[8]), Status: f[5]),
            "25" when f.Length >= 5 && Hex(f[2]) && (f[4] == "" || f.Length >= 6 && Hex(f[4]))
                => new(kind, f[4] == "" ? default : At(4), At(2)),
            "26" or "30" when f.Length >= 9 && Hex(f[2]) && Hex(f[5]) && Hex(f[7])
                => new(kind, At(5), At(7), f[3], Status: f[2], Seconds: Duration(f[4]),
                    Stacks: f.Length > 9 && Hex(f[9]) ? Id(f[9]) : null),
            "27" when f.Length >= 7 && Hex(f[2]) && Hex(f[6]) => new(kind, default, At(2), Code: f[6]),
            "33" when f.Length >= 4 && Hex(f[2]) && Hex(f[3]) => new(kind, default, default, Code: f[3], Instance: f[2]),
            "34" when f.Length >= 7 && Hex(f[2]) && Hex(f[6])
                => new(kind, At(2), Hex(f[4]) ? At(4) : At(2), Code: f[6]),
            "35" when f.Length >= 9 && Hex(f[2]) && Hex(f[4]) && Hex(f[8])
                => new(kind, At(2), At(4), Code: f[8]),
            "40" or "257" when f.Length >= 4 && Hex(f[3])
                => new(kind, default, default, Code: f[3], Location: f.Length > 4 && Hex(f[4]) ? f[4] : null),
            _ => null,
        };
        return row is not null && Label(row.Source.Name) && Label(row.Target.Name) && Label(row.Action) ? row : null;
    }

    private static bool Label(string? text) => text == null || text.Length <= 128 && !text.Any(char.IsControl);

    private static Event Ability(string[] fields, Actor source, Actor target)
    {
        long damage = 0, healing = 0, selfHealing = 0, counter = 0;
        bool critical = false, direct = false;
        for (var i = 8; i + 1 < Math.Min(24, fields.Length); i += 2)
        {
            if (!FfxivActionEffectDecoder.TryDecode(fields[i], fields[i + 1], out var effect)) continue;
            if (effect.IsHealing && effect.AppliesToSource) selfHealing += effect.Amount;
            else if (effect.IsHealing) healing += effect.Amount;
            else if (effect.IsOutgoingDamage)
            {
                damage += effect.Amount;
                if (effect.IsCounter) counter += effect.Amount;
            }
            else continue;
            critical |= effect.Critical;
            direct |= effect.DirectHit;
        }
        return new("ability", source, target, fields[5], damage, healing, selfHealing, counter, critical, direct,
            fields.Length > 24 ? Hp(fields[24]) : null, fields.Length > 25 ? Hp(fields[25]) : null);
    }
}
