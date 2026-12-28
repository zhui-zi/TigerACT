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
        var scan = new Scan(start, end, limit, anonymize,
            args.TryGetProperty("player", out var player) ? player.GetString() : null,
            args.TryGetProperty("action", out var action) ? action.GetString() : null, token);
        return scan.Run(new DirectoryInfo(logDirectory));
    }

    private static DateTimeOffset Time(JsonElement value)
    {
        var text = value.GetString();
        if (text is null || text.Length < 17 || !(text.EndsWith('Z') || text[^6] is '+' or '-') ||
            !value.TryGetDateTimeOffset(out var time))
            throw new ArgumentException("Use ISO 8601 timestamps with a UTC offset or Z.");
        return time;
    }

    private sealed class Scan(DateTimeOffset start, DateTimeOffset end, int limit, bool anonymize,
        string? player, string? action, CancellationToken token)
    {
        private const int MaxFiles = 16;
        private const int MaxEntries = 2048;
        private const int MaxLine = 16 * 1024;
        private const int BlockSize = 128 * 1024;
        private static readonly TimeSpan ClockSlack = TimeSpan.FromSeconds(30);
        private readonly byte[] buffer = new byte[BlockSize + MaxLine];
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly PriorityQueue<object, (DateTimeOffset Time, int Order)> events = new();
        private int remaining = 64 * 1024 * 1024;
        private int lines;
        private int matches;
        private bool incomplete;

        private bool Exhausted => remaining <= 0 || lines >= 500_000 || elapsed.ElapsedMilliseconds >= 4000;

        internal object Run(DirectoryInfo directory)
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

            return new
            {
                files_scanned = scanned,
                scan_truncated = incomplete || Exhausted,
                has_more = matches > limit,
                events = events.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element).ToArray(),
            };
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
            if (line.Length < 4 || line[2] != '|' || (line[0] != '2' && line[0] != '3') ||
                !Timestamp(line, out var at)) return true;
            if (start - at > ClockSlack) return false;
            if (at < start || at > end) return true;

            var fields = Encoding.UTF8.GetString(line).TrimEnd('\r').Split('|', 25);
            var row = Decode(fields);
            if (row is null || (action is not null && !row.Action.Contains(action, StringComparison.OrdinalIgnoreCase)))
                return true;
            var source = DisplayName(row.Source);
            var target = DisplayName(row.Target);
            if (player is not null && !string.Equals(player, source, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(player, target, StringComparison.OrdinalIgnoreCase)) return true;

            matches++;
            var priority = (at, -lines);
            if (events.Count == limit && events.TryPeek(out _, out var oldest) && priority.CompareTo(oldest) <= 0)
                return true;
            if (events.Count == limit) events.Dequeue();
            events.Enqueue(new
            {
                timestamp = at,
                kind = row.Kind,
                source,
                target,
                action = row.Action,
                damage = row.Damage,
                healing = row.Healing,
                self_healing = row.SelfHealing,
            }, priority);
            return true;
        }

        private string? DisplayName(string name)
            => name.Length == 0 ? null : anonymize ? DataPrivacy.Alias(name) : name;
    }

    private sealed record Event(string Kind, string Source, string Target, string Action,
        long Damage = 0, long Healing = 0, long SelfHealing = 0);

    private static bool Hex(string value) => uint.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);

    private static Event? Decode(string[] f)
    {
        Event? row = f[0] switch
        {
            "20" when f.Length >= 9 && Hex(f[2]) && Hex(f[4]) && Hex(f[6]) => new("cast", f[3], f[7], f[5]),
            "21" or "22" when f.Length >= 10 && Hex(f[2]) && Hex(f[4]) && Hex(f[6]) => Ability(f),
            "24" when f.Length >= 19 && Hex(f[2]) && Hex(f[17]) && f[4] is "DoT" or "HoT" &&
                      uint.TryParse(f[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var status) &&
                      uint.TryParse(f[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var amount)
                => new("periodic", status == 0 ? "" : f[18], f[3], f[4],
                    f[4] == "DoT" ? amount : 0, f[4] == "HoT" ? amount : 0),
            "25" when f.Length >= 6 && Hex(f[2]) && Hex(f[4]) => new("death", f[5], f[3], ""),
            "26" or "30" when f.Length >= 9 && Hex(f[2]) && Hex(f[5]) && Hex(f[7])
                => new(f[0] == "26" ? "status_gain" : "status_loss", f[6], f[8], f[3]),
            _ => null,
        };
        return row is not null && Label(row.Source) && Label(row.Target) && Label(row.Action) ? row : null;
    }

    private static bool Label(string text)
        => text.Length <= 128 && !text.Any(char.IsControl) && !(text.Length == 8 && Hex(text));

    private static Event Ability(string[] fields)
    {
        long damage = 0, healing = 0, selfHealing = 0;
        for (var i = 8; i + 1 < Math.Min(24, fields.Length); i += 2)
        {
            if (FfxivActionEffectDecoder.TryDecodeDamage(fields[i], fields[i + 1], out var amount, out _, out _))
                damage += amount;
            else if (FfxivActionEffectDecoder.TryDecodeHealing(fields[i], fields[i + 1], out amount, out _, out var toSource))
            {
                if (toSource) selfHealing += amount;
                else healing += amount;
            }
        }
        return new("ability", fields[3], fields[7], fields[5], damage, healing, selfHealing);
    }
}
