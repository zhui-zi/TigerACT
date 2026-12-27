using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TigerACT.Protocol;

namespace TigerACT.ActRuntime;

public enum ImportedLogOutcome
{
    Unknown = 0,
    Cleared = 1,
    Wipe = 2,
}

public sealed record ImportedLogEncounter(
    int Index,
    ActEncounterSnapshot Snapshot,
    ImportedLogOutcome Outcome,
    int StartLineNumber,
    int EndLineNumber,
    int LineCount,
    IReadOnlyList<string> ContextHeaderLines)
{
    // Replay the same ACT estimates, including simulated hit flags, at the original line.
    internal IReadOnlyDictionary<int, List<ImportedDamageShare>> DamageShares { get; init; } =
        new Dictionary<int, List<ImportedDamageShare>>();
    internal bool UseConfirmedDamage { get; init; }
}

public sealed record ImportedLogSession(
    string FilePath,
    string FileName,
    long FileSizeBytes,
    int TotalLines,
    IReadOnlyList<ImportedLogEncounter> Encounters);

/// <summary>
/// Streams standard FFXIV ACT Network_*.log files offline, splits them into individual
/// encounters, and reconstructs full combatant totals, rDPS estimates, per-skill drill-down
/// summaries, and death recaps without touching live parser state.
/// </summary>
public static class NetworkLogImporter
{
    private static readonly TimeSpan IdleEncounterSplitGap = TimeSpan.FromSeconds(30);

    private static readonly IReadOnlyDictionary<byte, string> JobCodesById = new Dictionary<byte, string>
    {
        [1] = "GLA", [2] = "PGL", [3] = "MRD", [4] = "LNC", [5] = "ARC", [6] = "CNJ", [7] = "THM",
        [19] = "PLD", [20] = "MNK", [21] = "WAR", [22] = "DRG", [23] = "BRD", [24] = "WHM", [25] = "BLM",
        [26] = "ACN", [27] = "SMN", [28] = "SCH", [29] = "ROG", [30] = "NIN", [31] = "MCH", [32] = "DRK",
        [33] = "AST", [34] = "SAM", [35] = "RDM", [36] = "BLU", [37] = "GNB", [38] = "DNC", [39] = "RPR",
        [40] = "SGE", [41] = "VPR", [42] = "PCT",
    };

    public static async Task<ImportedLogSession> ImportFileAsync(
        string filePath,
        Func<uint, string?>? resolveStatusName = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        Func<uint, string, bool>? isLimitBreakAction = null,
        IReadOnlySet<uint>? dutyDamageTerritories = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("ACT network log file was not found.", fullPath);
        }

        var fileInfo = new FileInfo(fullPath);
        var totalBytes = Math.Max(1L, fileInfo.Length);
        return await Task.Run(() =>
        {
            using var reader = new NetworkLogReader(fullPath);
            using var parser = new LogStreamParser(fullPath, resolveStatusName, isLimitBreakAction, dutyDamageTerritories);
            var lineNumber = 0;
            var lastReportedPct = -1;
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                parser.ProcessLine(lineNumber++, line);
                if (progress is not null && (lineNumber & 0x3FF) == 0)
                {
                    var pct = (int)Math.Clamp(reader.Position * 100L / totalBytes, 0, 100);
                    if (pct != lastReportedPct)
                    {
                        lastReportedPct = pct;
                        progress.Report(pct / 100.0);
                    }
                }
            }

            progress?.Report(1.0);
            var encounters = parser.Finish();
            return new ImportedLogSession(
                fullPath,
                fileInfo.Name,
                fileInfo.Length,
                lineNumber,
                encounters);
        }, cancellationToken).ConfigureAwait(false);
    }

    public static ImportedLogSession ImportLines(
        IEnumerable<string> lines,
        string virtualName = "imported.log",
        Func<uint, string?>? resolveStatusName = null,
        Func<uint, string, bool>? isLimitBreakAction = null,
        IReadOnlySet<uint>? dutyDamageTerritories = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        using var parser = new LogStreamParser(virtualName, resolveStatusName, isLimitBreakAction, dutyDamageTerritories);
        var lineNumber = 0;
        long bytes = 0;
        foreach (var line in lines)
        {
            if (line is null) continue;
            bytes += Encoding.UTF8.GetByteCount(line) + 2;
            parser.ProcessLine(lineNumber++, line);
        }

        return new ImportedLogSession(
            virtualName,
            Path.GetFileName(virtualName),
            bytes,
            lineNumber,
            parser.Finish());
    }

    /// <summary>
    /// Extracts a single imported encounter together with its context header lines
    /// into a standalone ACT Network_*.log file.
    /// </summary>
    public static async Task ExportEncounterLogAsync(
        string sourceFilePath,
        ImportedLogEncounter encounter,
        string destinationFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        ArgumentNullException.ThrowIfNull(encounter);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationFilePath);

        await Task.Run(() =>
        {
            var destDir = Path.GetDirectoryName(destinationFilePath);
            if (!string.IsNullOrWhiteSpace(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            var staging = $"{destinationFilePath}.{Guid.NewGuid():N}.part";
            try
            {
                using var reader = new NetworkLogReader(sourceFilePath);
                using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
                {
                    foreach (var header in encounter.ContextHeaderLines)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.WriteLine(header);
                    }

                    // Capture eligibility belongs to the entire file, including markers after a pull.
                    var marked = false;
                    var index = 0;
                    while (reader.ReadLine() is { } line)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var marker = !marked && FflogsCaptureGuard.IsNonOpcodeMarkerLine(line);
                        marked |= marker;
                        if (marker || index >= encounter.StartLineNumber && index <= encounter.EndLineNumber)
                            writer.WriteLine(line);
                        index++;
                        if (marked && index > encounter.EndLineNumber) break;
                    }
                    if (index <= encounter.EndLineNumber) throw new InvalidDataException("日志已变更，请重新导入。");
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staging, destinationFilePath);
            }
            finally { File.Delete(staging); }
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static bool TryParseLogLineHeader(
        string line,
        out string lineType,
        out DateTimeOffset timestamp,
        out string[] fields)
    {
        if (!ParsedLogLine.TryHeader(line, out var type, out timestamp))
        {
            lineType = string.Empty;
            fields = [];
            return false;
        }
        fields = ParsedLogLine.Split(line);
        lineType = fields[0].Trim();
        return true;
    }

    internal static string RebaseLogLineTimestamp(string line, DateTimeOffset newTimestamp)
    {
        var first = line.IndexOf('|');
        if (first < 0)
        {
            return line;
        }

        var second = line.IndexOf('|', first + 1);
        if (second < 0)
        {
            return line;
        }

        var formatted = newTimestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);
        return string.Concat(line.AsSpan(0, first + 1), formatted, line.AsSpan(second));
    }

    private sealed class LogStreamParser : IDisposable
    {
        private readonly ImportedPeriodicDamage periodicDamage = new();
        public void Dispose() => periodicDamage.Dispose();

        private readonly string sourceIdentity;
        private readonly Func<uint, string?>? resolveStatusName;
        private readonly Func<uint, string, bool>? isLimitBreakAction;
        private readonly List<ImportedLogEncounter> completed = [];
        private readonly IReadOnlySet<uint>? dutyDamageTerritories;

        // Rolling session context across the file
        private uint currentTerritoryId;
        private string currentZoneName = string.Empty;
        private string? lastZoneLine;
        private string? lastPrimaryPlayerLine;
        private string? lastPartyListLine;
        private readonly LogActors roster = new();
        private readonly PeriodicHealingTracker prePullRegens = new();
        private readonly Dictionary<string, string> actorAddLineById = new(StringComparer.OrdinalIgnoreCase);

        // Active fight builder
        private ActiveEncounterBuilder? active;
        private bool identitiesChanged;
        private readonly HashSet<string> includedActors = new(StringComparer.OrdinalIgnoreCase);
        private List<string> headers = [];
        private int nextEncounterIndex = 1;
        private readonly List<OpeningLine> opening = [];
        private readonly Queue<OpeningLine> preCombatHeals = [];
        private bool IsDuty => dutyDamageTerritories?.Contains(currentTerritoryId) == true;

        private readonly record struct OpeningLine(int Number, DateTimeOffset Time, string Raw, string[] Fields);

        public LogStreamParser(string sourceIdentity, Func<uint, string?>? resolveStatusName,
            Func<uint, string, bool>? isLimitBreakAction, IReadOnlySet<uint>? dutyDamageTerritories)
        {
            this.sourceIdentity = sourceIdentity;
            this.resolveStatusName = resolveStatusName;
            this.isLimitBreakAction = isLimitBreakAction;
            this.dutyDamageTerritories = dutyDamageTerritories;
        }

        public void ProcessLine(int lineNumber, string rawLine)
        {
            if (!ParsedLogLine.TryHeader(rawLine, out var header, out var timestamp)) return;
            if (header is not ("01" or "02" or "03" or "11" or "20" or "21" or "22" or "24" or "25"
                or "26" or "30" or "33" or "37" or "260"))
            {
                active?.ObserveNonCombatLine(lineNumber);
                return;
            }

            var fields = ParsedLogLine.Split(rawLine);
            if (opening.Count > 0 && (timestamp - opening[0].Time > TimeSpan.FromSeconds(2) || opening.Count >= 1024))
                FlushOpening();
            if (opening.Count > 0 || (active is null && dutyDamageTerritories is { Count: > 0 } &&
                header is "21" or "22" or "24" && IsMeaningfulCombatTrigger(fields[0], fields)))
            {
                opening.Add(new(lineNumber, timestamp, rawLine, fields));
                return;
            }
            ProcessParsed(lineNumber, timestamp, rawLine, fields);
        }

        private void FlushOpening()
        {
            if (opening.Count == 0) return;
            // Joining an active duty can deliver attacks before ChangeZone. Move only the
            // header and initial roster when a result in that duty confirms the opening hit.
            var zone = opening.FindIndex(static line => line.Fields[0] == "01");
            if (zone > 0 && ConfirmsOpening(zone))
            {
                Accept(opening[zone]);
                opening.RemoveAt(zone);
                for (var i = zone; i < opening.Count;)
                {
                    var type = opening[i].Fields[0];
                    if (type is "26" or "30") { i++; continue; }
                    if (type is not ("02" or "03" or "11")) break;
                    Accept(opening[i]);
                    opening.RemoveAt(i);
                }
            }
            foreach (var line in opening) Accept(line);
            opening.Clear();

            void Accept(OpeningLine line) => ProcessParsed(line.Number, line.Time, line.Raw, line.Fields);
        }

        private bool ConfirmsOpening(int zone)
        {
            var change = opening[zone].Fields;
            var index = opening.FindIndex(0, zone, static line => line.Fields[0] is "21" or "22");
            if (index < 0) return false;
            var action = opening[index].Fields;
            if (action.Length <= 44 || (index > 0 && opening[0].Fields[2] != action[6])) return false;
            if (change.Length < 4 || !uint.TryParse(change[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ||
                dutyDamageTerritories?.Contains(id) != true || string.IsNullOrWhiteSpace(action[44])) return false;
            for (var i = 1; i < opening.Count; i++)
            {
                var fields = opening[i].Fields;
                if (fields[0] == "01" && i != zone || fields[0] == "33" ||
                    fields[0] == "260" && fields.Length >= 4 && fields[2] == "0" && fields[3] == "0") break;
                if (fields[0] == "37" && fields.Length >= 6 &&
                    fields[2].Equals(action[6], StringComparison.OrdinalIgnoreCase) &&
                    fields[4].Equals(action[44], StringComparison.OrdinalIgnoreCase))
                    return i > zone && long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            }
            return false;
        }

        private void ProcessParsed(int lineNumber, DateTimeOffset timestamp, string rawLine, string[] fields)
        {
            var type = fields[0].Trim();
            switch (type)
            {
                case "01":
                    FinalizeActive(timestamp, lineNumber - 1, ImportedLogOutcome.Unknown);
                    prePullRegens.Clear();
                    if (fields.Length >= 4)
                    {
                        uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out currentTerritoryId);
                        currentZoneName = fields[3].Trim();
                    }
                    lastZoneLine = rawLine;
                    roster.ResetZone();
                    actorAddLineById.Clear();
                    break;

                case "02":
                    roster.Observe(type, fields);
                    lastPrimaryPlayerLine = rawLine;
                    identitiesChanged = true;
                    break;

                case "03":
                    if (roster.Observe(type, fields) is { } actorId)
                    {
                        if (active is not null) includedActors.Add(actorId);
                        actorAddLineById[actorId] = rawLine;
                        identitiesChanged |= IsPlayerActorId(actorId);
                    }
                    active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                    break;

                case "11":
                    roster.Observe(type, fields);
                    lastPartyListLine = rawLine;
                    identitiesChanged = true;
                    active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                    break;

                case "33":
                    if (fields.Length >= 4)
                    {
                        var command = fields[3].Trim();
                        if (command is "40000003" or "40000005" or "40000010" or "40000006")
                            prePullRegens.Clear();
                        if (string.Equals(command, "40000003", StringComparison.OrdinalIgnoreCase))
                        {
                            active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                            FinalizeActive(timestamp, lineNumber, ImportedLogOutcome.Cleared);
                            return;
                        }
                        if (string.Equals(command, "40000005", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(command, "40000010", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(command, "40000006", StringComparison.OrdinalIgnoreCase))
                        {
                            active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                            FinalizeActive(timestamp, lineNumber, ImportedLogOutcome.Wipe);
                            return;
                        }
                        if (string.Equals(command, "40000001", StringComparison.OrdinalIgnoreCase))
                        {
                            FinalizeActive(timestamp, lineNumber - 1, ImportedLogOutcome.Unknown);
                        }
                    }
                    active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                    break;

                case "260":
                    if (fields.Length >= 4 &&
                        fields[2].Trim() == "0" &&
                        fields[3].Trim() == "0")
                    {
                        active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                        FinalizeActive(timestamp, lineNumber, ImportedLogOutcome.Unknown);
                        return;
                    }
                    if (active is null && IsDuty && fields.Length >= 4 && fields[2] == "1")
                    {
                        // Combat can begin with healing, several seconds before the first damaging hit.
                        TrimHeals(timestamp);
                        var first = preCombatHeals.TryPeek(out var heal) ? heal.Number : lineNumber;
                        active = BeginEncounter(timestamp, first);
                        while (preCombatHeals.TryDequeue(out var item))
                        {
                            CaptureParticipants(item.Fields[0], item.Fields);
                            active.ObserveRawLine(item.Time, item.Raw, item.Fields, item.Number);
                        }
                    }
                    active?.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
                    break;

                case "21":
                case "22":
                case "24":
                case "25":
                case "26":
                case "30":
                case "37":
                case "20":
                    HandleCombatLine(lineNumber, type, timestamp, rawLine, fields);
                    break;

                default:
                    active?.ObserveNonCombatLine(lineNumber);
                    break;
            }
            // A tagged ground effect can share the target and timestamp of a pooled tick.
            // It already has a source and must never enter the pooled estimates.
            if (type != "24" || IsSharedDamageTick(fields))
                periodicDamage.Observe(timestamp, rawLine, active);
        }

        public IReadOnlyList<ImportedLogEncounter> Finish()
        {
            FlushOpening();
            if (active is not null)
            {
                FinalizeActive(active.LastCombatTime, active.LastLineNumber, ImportedLogOutcome.Unknown);
            }

            return completed;
        }

        private void HandleCombatLine(int lineNumber, string type, DateTimeOffset timestamp, string rawLine, string[] fields)
        {
            if (active is not null &&
                active.HasMeaningfulCombat &&
                timestamp - active.LastCombatTime > IdleEncounterSplitGap)
            {
                FinalizeActive(active.LastCombatTime, active.LastCombatLineNumber, ImportedLogOutcome.Unknown);
            }

            var startsFight = type is "21" or "22" or "24" or "25" && IsMeaningfulCombatTrigger(type, fields);
            if (active is null)
            {
                if (!startsFight)
                {
                    if (type is "26" or "30" or "25") prePullRegens.Observe(timestamp, fields, rawLine);
                    if (IsDuty && IsPlayerHealing(type, fields))
                    {
                        TrimHeals(timestamp);
                        preCombatHeals.Enqueue(new(lineNumber, timestamp, rawLine, fields));
                    }
                    return;
                }

                preCombatHeals.Clear();
                active = BeginEncounter(timestamp, lineNumber);
            }

            else if (identitiesChanged)
            {
                active.RefreshContext();
            }

            identitiesChanged = false;
            CaptureParticipants(type, fields);
            active.ObserveRawLine(timestamp, rawLine, fields, lineNumber);
        }

        private ActiveEncounterBuilder BeginEncounter(DateTimeOffset timestamp, int lineNumber)
        {
            var builder = new ActiveEncounterBuilder(sourceIdentity, nextEncounterIndex, currentTerritoryId,
                currentZoneName, timestamp, lineNumber, CaptureContextHeaderLines(timestamp), roster,
                resolveStatusName, isLimitBreakAction, useConfirmedDamage: IsDuty);
            prePullRegens.Clear();
            return builder;
        }

        private void TrimHeals(DateTimeOffset timestamp)
        {
            while (preCombatHeals.TryPeek(out var item) &&
                   (timestamp - item.Time > TimeSpan.FromSeconds(2) || preCombatHeals.Count >= 1024))
                preCombatHeals.Dequeue();
        }

        private bool IsPlayerHealing(string type, string[] fields)
        {
            if (type == "24") return fields.Length > 6 && fields[4] == "HoT" && IsPlayerActorId(fields[2]);
            if (type is not ("21" or "22") || fields.Length < 10 || !IsPlayerOrOwnedPet(fields[2])) return false;
            for (var i = 8; i + 1 < Math.Min(24, fields.Length); i += 2)
                if (FfxivActionEffectDecoder.TryDecodeHealing(fields[i], fields[i + 1], out var heal, out _, out _) && heal > 0)
                    return true;
            return false;
        }

        private bool IsMeaningfulCombatTrigger(string type, string[] fields)
        {
            if (type is "21" or "22")
            {
                if (fields.Length < 10)
                {
                    return false;
                }

                var sourceId = NormalizeActorId(fields[2]);
                var targetId = NormalizeActorId(fields[6]);
                var sourceOwned = IsPlayerOrOwnedPet(sourceId);
                var targetOwned = IsPlayerOrOwnedPet(targetId);
                if (!sourceOwned && !targetOwned)
                {
                    return false;
                }

                for (var i = 8; i + 1 < Math.Min(24, fields.Length); i += 2)
                {
                    if (FfxivActionEffectDecoder.TryDecodeDamage(fields[i], fields[i + 1], out var dmg, out _, out _) && dmg > 0)
                        return true;
                }

                return false;
            }

            if (type == "24" && fields.Length >= 19)
            {
                var kind = fields[4].Trim();
                if (!string.Equals(kind, "DoT", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                var targetId = NormalizeActorId(fields[2]);
                var sourceId = NormalizeActorId(fields[17]);
                return IsPlayerOrOwnedPet(sourceId) || IsPlayerOrOwnedPet(targetId);
            }

            return false;
        }

        private bool IsPlayerOrOwnedPet(string actorId)
        {
            if (string.IsNullOrEmpty(actorId))
            {
                return false;
            }

            if (IsPlayerActorId(actorId))
            {
                return true;
            }

            if (roster.Owners.TryGetValue(actorId, out var ownerId) && IsPlayerActorId(ownerId))
            {
                return true;
            }

            return false;
        }

        private IReadOnlyList<string> CaptureContextHeaderLines(DateTimeOffset timestamp)
        {
            headers = [];
            includedActors.Clear();
            if (!string.IsNullOrEmpty(lastZoneLine))
            {
                headers.Add(lastZoneLine);
            }
            if (!string.IsNullOrEmpty(lastPrimaryPlayerLine))
            {
                headers.Add(lastPrimaryPlayerLine);
            }

            if (!string.IsNullOrEmpty(roster.PrimaryId) && actorAddLineById.TryGetValue(roster.PrimaryId, out var selfLine))
            {
                headers.Add(selfLine);
                includedActors.Add(roster.PrimaryId);
            }

            foreach (var memberId in roster.Party)
            {
                if (includedActors.Add(memberId) && actorAddLineById.TryGetValue(memberId, out var line))
                {
                    headers.Add(line);
                }
            }

            if (!string.IsNullOrEmpty(lastPartyListLine))
            {
                headers.Add(lastPartyListLine);
            }

            foreach (var header in prePullRegens.Headers(timestamp))
            {
                CaptureParticipants("26", ParsedLogLine.Split(header));
                headers.Add(header);
            }
            return headers;
        }

        // Copy only pre-pull actor records actually needed by this pull. A fixed roster
        // cutoff can drop the newest pets after several hundred despawns in one zone.
        private void CaptureParticipants(string type, string[] fields)
        {
            if (type is "26" or "30")
            {
                if (fields.Length > 5) IncludeActor(fields[5]);
            }
            else if (fields.Length > 2) IncludeActor(fields[2]);
            var other = type switch
            {
                "21" or "22" or "20" => 6,
                "24" => 17,
                "25" => 4,
                "26" or "30" => 7,
                _ => -1,
            };
            if (other >= 0 && other < fields.Length) IncludeActor(fields[other]);
        }

        private void IncludeActor(string rawId)
        {
            var id = rawId.Length == 8 ? rawId : NormalizeActorId(rawId);
            if (!includedActors.Add(id)) return;
            if (roster.Owners.TryGetValue(id, out var owner)) IncludeActor(owner);
            if (actorAddLineById.TryGetValue(id, out var header)) headers.Add(header);
        }

        private void FinalizeActive(DateTimeOffset endTime, int endLineNumber, ImportedLogOutcome outcome)
        {
            preCombatHeals.Clear();
            if (active is null)
            {
                return;
            }

            if (identitiesChanged) active.RefreshContext();
            periodicDamage.Flush();
            var built = active.Build(endTime, Math.Max(active.StartLineNumber, endLineNumber), outcome);
            active = null;
            if (built is not null)
            {
                completed.Add(built);
                nextEncounterIndex++;
            }
        }
    }

    internal sealed class LogActors
    {
        internal string PrimaryId { get; private set; } = string.Empty;
        internal readonly Dictionary<string, ActorInfo> Actors = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, string> Owners = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Party = new(StringComparer.OrdinalIgnoreCase);

        internal void ResetZone()
        {
            Actors.Clear();
            Owners.Clear();
            var local = Names.GetValueOrDefault(PrimaryId);
            Names.Clear();
            if (local is not null) Names[PrimaryId] = local;
        }

        internal string? Observe(string type, string[] fields)
        {
            if (type == "11")
            {
                Party.Clear();
                if (fields.Length >= 4 && int.TryParse(fields[2], CultureInfo.InvariantCulture, out var count))
                    for (var i = 0; i < count && i + 3 < fields.Length; i++)
                        if (NormalizeActorId(fields[i + 3]) is { Length: > 0 } member) Party.Add(member);
                return null;
            }

            if (fields.Length < 4 || type is not ("02" or "03")) return null;
            var id = NormalizeActorId(fields[2]);
            if (id.Length == 0) return null;
            var name = fields[3].Trim();
            if (name.Length > 0) Names[id] = name;
            if (type == "02") PrimaryId = id;
            else if (fields.Length >= 7)
            {
                byte.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var job);
                var owner = NormalizeActorId(fields[6]);
                if (owner is "" or "0" or "00000000") Owners.Remove(id);
                else Owners[id] = owner;
                var world = fields.Length > 8 ? fields[8].Trim() : string.Empty;
                Actors[id] = new(JobCodesById.GetValueOrDefault(job, string.Empty), world);
            }
            return id;
        }

        internal bool LearnPlayer(string[] fields, int index)
        {
            if (index + 1 >= fields.Length || !IsPlayerActorId(fields[index])) return false;
            var id = fields[index].Length == 8 ? fields[index] : NormalizeActorId(fields[index]);
            var name = fields[index + 1].Trim();
            if (name.Length == 0 || !Names.TryAdd(id, name)) return false;
            Actors.TryAdd(id, new ActorInfo(string.Empty, string.Empty));
            return true;
        }

        internal List<ActPlayerIdentity> Identities()
        {
            var result = new List<ActPlayerIdentity>();
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in Party.Prepend(PrimaryId).Concat(Actors.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!IsPlayerActorId(id)) continue;
                var actor = Actors.GetValueOrDefault(id);
                var player = new ActPlayerIdentity(Names.GetValueOrDefault(id, id), actor?.World ?? string.Empty,
                    actor?.JobCode ?? string.Empty, id == PrimaryId, IsDead: false)
                {
                    LogActorId = id.ToUpperInvariant(),
                    EntityId = uint.Parse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    PartyGroup = Party.Contains(id) ? 1 : 0,
                };
                if (!labels.Add(player.DisplayName)) player = player with { World = id };
                result.Add(player);
            }
            return result;
        }
    }

    private static bool IsSharedDamageTick(string[] fields)
        => fields.Length >= 19 && fields[4].Equals("DoT", StringComparison.OrdinalIgnoreCase) &&
           uint.TryParse(fields[5], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var status) && status == 0;

    internal sealed class ActiveEncounterBuilder
    {
        private readonly string sourceIdentity;
        private readonly int encounterIndex;
        private readonly uint territoryId;
        private readonly string zoneName;
        private readonly DateTimeOffset startTime;
        private readonly int startLineNumber;
        private readonly IReadOnlyList<string> contextHeaderLines;
        private readonly EncounterDetailTracker detailTracker;
        private readonly Func<uint, string, bool>? isLimitBreakAction;
        private readonly RaidDpsEstimator raidDpsEstimator;
        private readonly Dictionary<string, PlayerAccumulator> players = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> enemyDamageReceived = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(DateTime Time, uint Target), (DateTimeOffset At, int Line, string Name)> sharedTicks = [];
        private readonly Dictionary<int, List<ImportedDamageShare>> damageShares = [];
        private readonly IReadOnlyDictionary<int, List<ImportedDamageShare>>? replayShares;
        private readonly EffectiveDamageLedger? dutyDamage;
        private readonly List<EffectiveDamageEvent> confirmed = [];
        private List<EffectiveDamageEvent>? rawFallback;
        private int confirmedCursor;
        private IReadOnlyList<ActPlayerIdentity> identities;
        private readonly LogActors roster;
        private readonly Dictionary<string, ActPlayerIdentity> identityByActorId = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ActPlayerIdentity?> identityByName = new(StringComparer.OrdinalIgnoreCase);
        private DateTimeOffset firstCombatTime;
        private DateTimeOffset lastCombatTime;
        private int lastCombatLineNumber;
        private int lastLineNumber;
        private bool hasMeaningfulCombat;

        public ActiveEncounterBuilder(
            string sourceIdentity,
            int encounterIndex,
            uint territoryId,
            string zoneName,
            DateTimeOffset startTime,
            int startLineNumber,
            IReadOnlyList<string> contextHeaderLines,
            LogActors roster,
            Func<uint, string?>? resolveStatusName,
            Func<uint, string, bool>? isLimitBreakAction = null,
            IReadOnlyDictionary<int, List<ImportedDamageShare>>? replayShares = null,
            bool useConfirmedDamage = false)
        {
            this.replayShares = replayShares;
            this.isLimitBreakAction = isLimitBreakAction;
            this.sourceIdentity = sourceIdentity;
            this.encounterIndex = encounterIndex;
            this.territoryId = territoryId;
            this.zoneName = zoneName;
            this.startTime = startTime;
            firstCombatTime = startTime;
            lastCombatTime = startTime;
            this.startLineNumber = startLineNumber;
            lastCombatLineNumber = startLineNumber;
            lastLineNumber = startLineNumber;
            this.contextHeaderLines = contextHeaderLines;
            this.roster = roster;
            identities = roster.Identities();
            RebuildIdentityLookup();

            detailTracker = new EncounterDetailTracker(resolveStatusName: resolveStatusName, isLimitBreakAction: isLimitBreakAction);
            detailTracker.StartEncounter(identities, roster.Owners);
            raidDpsEstimator = new RaidDpsEstimator();
            raidDpsEstimator.StartEncounter(startTime);
            if (useConfirmedDamage)
            {
                dutyDamage = new EffectiveDamageLedger(isLimitBreakAction: isLimitBreakAction);
                dutyDamage.StartEncounter(identities);
                foreach (var header in contextHeaderLines)
                    if (header.StartsWith("03|", StringComparison.Ordinal))
                        dutyDamage.ObserveRawLine(startTime, header);
                // Some ACT exports lack EffectResult. Keep raw hits until the first matching result.
                if (replayShares is null) rawFallback = [];
            }
            foreach (var header in contextHeaderLines)
                if (header.StartsWith("26|", StringComparison.Ordinal) &&
                    TryParseLogLineHeader(header, out _, out var applied, out var fields))
                    ObserveRawLine(applied, header, fields, startLineNumber);
        }

        public int StartLineNumber => startLineNumber;
        public DateTimeOffset LastCombatTime => lastCombatTime;
        public int LastCombatLineNumber => lastCombatLineNumber;
        public int LastLineNumber => lastLineNumber;
        public bool HasMeaningfulCombat => hasMeaningfulCombat;

        public void RefreshContext()
        {
            identities = roster.Identities();
            RebuildIdentityLookup();
        }

        public void ObserveNonCombatLine(int lineNumber)
        {
            if (lineNumber > lastLineNumber)
            {
                lastLineNumber = lineNumber;
            }
        }

        public void ObserveRawLine(DateTimeOffset timestamp, string rawLine, string[] fields, int lineNumber)
        {
            if (lineNumber > lastLineNumber)
            {
                lastLineNumber = lineNumber;
            }

            if (fields.Length >= 2 && fields[0] is "21" or "22" or "24" or "25")
            {
                var learned = roster.LearnPlayer(fields, 2);
                if (fields[0] != "25") learned |= roster.LearnPlayer(fields, fields[0] == "24" ? 17 : 6);
                if (learned) RefreshContext();
            }
            else if (fields.Length >= 9 && fields[0] == "26")
            {
                if (roster.LearnPlayer(fields, 5) | roster.LearnPlayer(fields, 7)) RefreshContext();
            }
            var line = new ParsedLogLine(timestamp, fields);
            if (dutyDamage is not null)
            {
                var changed = dutyDamage.Observe(line, identities);
                if (dutyDamage.HasActionConfirmation)
                {
                    rawFallback = null;
                    if (changed) ApplyConfirmedDamage();
                    if (fields[0] == "37" && changed) lastCombatLineNumber = lineNumber;
                }
            }
            // Keep healing in exported pulls without extending the damage window.
            if (detailTracker.Observe(line, identities)) lastCombatLineNumber = lineNumber;
            // The estimator normalizes player names, so use actor IDs for the offline ledger.
            if (fields.Length >= 9 && fields[0] is "26" or "30")
            {
                var status = (string[])fields.Clone();
                if (IsPlayerActorId(status[5])) status[6] = NormalizeActorId(status[5]);
                if (IsPlayerActorId(status[7])) status[8] = NormalizeActorId(status[7]);
                raidDpsEstimator.Observe(new ParsedLogLine(timestamp, status));
            }
            else raidDpsEstimator.Observe(line);

            if (fields.Length < 2)
            {
                return;
            }

            var type = fields[0].Trim();
            switch (type)
            {
                case "21":
                case "22":
                    ObserveAbility(timestamp, fields, lineNumber);
                    break;
                case "24":
                    ObservePeriodicDamage(timestamp, fields, lineNumber);
                    break;
                case "25":
                    ObserveDeath(timestamp, fields, lineNumber);
                    break;
            }
        }

        private static bool IsHostile(ActPlayerIdentity? owner, ActPlayerIdentity? target)
            => target is null || (owner is not null && owner.EntityId != target.EntityId &&
                (owner.PartyGroup == 0 || target.PartyGroup != owner.PartyGroup));

        private void ObserveAbility(DateTimeOffset timestamp, string[] fields, int lineNumber)
        {
            if (fields.Length < 10)
            {
                return;
            }

            var sourceId = NormalizeActorId(fields[2]);
            var sourceName = fields[3].Trim();
            uint.TryParse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var actionId);
            var actionName = fields[5].Trim();
            var targetId = NormalizeActorId(fields[6]);
            var targetName = fields[7].Trim();
            var owner = fields.Length > 46 && IsPlayerActorId(fields[46])
                ? ResolvePlayerOwner(NormalizeActorId(fields[46]), string.Empty)
                : ResolvePlayerOwner(sourceId, sourceName);
            var targetPlayer = ResolvePlayerOwner(targetId, targetName);
            var isLimitBreak = isLimitBreakAction?.Invoke(actionId, actionName) == true ||
                               string.Equals(sourceName, ChineseCombatChatContext.LimitBreakActorName, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(sourceId, "E0000000", StringComparison.OrdinalIgnoreCase) &&
                               actionName.Contains("Limit", StringComparison.OrdinalIgnoreCase);

            // Inspect all 8 effect slots (pairs starting at field index 8: flags, value).
            var maxSlotPairs = Math.Min(8, (fields.Length - 8) / 2);
            for (var slot = 0; slot < maxSlotPairs; slot++)
            {
                var flagsText = fields[8 + (slot * 2)];
                var valueText = fields[9 + (slot * 2)];
                if (string.IsNullOrEmpty(flagsText) || string.IsNullOrEmpty(valueText) || flagsText == "0")
                {
                    continue;
                }

                if (FfxivActionEffectDecoder.TryDecodeDamage(flagsText, valueText, out var amount, out var crit, out var dh) &&
                    amount > 0)
                {
                    if ((owner is not null || isLimitBreak) && IsHostile(owner, targetPlayer))
                    {
                        MarkCombatActivity(timestamp, lineNumber);
                        if (dutyDamage is null || rawFallback is not null)
                            QueueRawDamage(new(timestamp, sourceId, sourceName, owner?.CombatantId ?? string.Empty,
                                targetId, targetName, string.IsNullOrWhiteSpace(actionName) ? "Attack" : actionName,
                                amount, crit, dh, IsPeriodic: false, isLimitBreak));
                    }
                    else if (targetPlayer is not null && owner is null)
                    {
                        MarkCombatActivity(timestamp, lineNumber);
                        GetOrCreatePlayer(targetPlayer);
                    }
                }
            }
        }

        private void ObservePeriodicDamage(DateTimeOffset timestamp, string[] fields, int lineNumber)
        {
            if (fields.Length < 19 || !string.Equals(fields[4].Trim(), "DoT", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var targetId = NormalizeActorId(fields[2]);
            var targetName = fields[3].Trim();
            if (!long.TryParse(fields[6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            {
                return;
            }

            if (IsSharedDamageTick(fields))
            {
                if (replayShares is not null)
                {
                    if (replayShares.TryGetValue(lineNumber, out var shares))
                        foreach (var share in shares)
                            CreditPeriodicDamage(timestamp, lineNumber, targetId, targetName,
                                FormatActorId(share.SourceId), string.Empty, share.Amount, share.Action, share.Critical, share.DirectHit, shared: true);
                }
                else if (uint.TryParse(targetId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var target))
                    sharedTicks[(timestamp.LocalDateTime, target)] = (timestamp, lineNumber, targetName);
                return;
            }

            CreditPeriodicDamage(timestamp, lineNumber, targetId, targetName,
                NormalizeActorId(fields[17]), fields[18].Trim(), amount, "DoT", false, false);
        }

        internal void ApplyDamageShare(DateTime timestamp, uint target, ImportedDamageShare share)
        {
            if (!sharedTicks.TryGetValue((timestamp, target), out var tick)) return;
            if (!damageShares.TryGetValue(tick.Line, out var shares)) damageShares.Add(tick.Line, shares = []);
            shares.Add(share);
            CreditPeriodicDamage(tick.At, tick.Line, FormatActorId(target), tick.Name,
                FormatActorId(share.SourceId), string.Empty, share.Amount, share.Action, share.Critical, share.DirectHit, shared: true);
        }

        private void CreditPeriodicDamage(DateTimeOffset timestamp, int lineNumber, string targetId, string targetName,
            string sourceId, string sourceName, long amount, string action, bool critical, bool direct, bool shared = false)
        {
            var owner = ResolvePlayerOwner(sourceId, sourceName);
            var targetPlayer = ResolvePlayerOwner(targetId, targetName);

            if (owner is null || !IsHostile(owner, targetPlayer)) return;
            MarkCombatActivity(timestamp, lineNumber);
            if (shared && dutyDamage is not null)
                dutyDamage.ObserveNormalizedDamage(new(timestamp, sourceId, owner.DisplayName, owner.CombatantId,
                    targetId, targetName, action, amount, IsPeriodic: true, IsPartyOwned: true, IsPartyTarget: false,
                    critical, direct), identities);
            if (dutyDamage is null || rawFallback is not null)
                QueueRawDamage(new(timestamp, sourceId, owner.DisplayName, owner.CombatantId, targetId, targetName,
                    action, amount, critical, direct, IsPeriodic: true));
        }

        private void QueueRawDamage(EffectiveDamageEvent item)
        {
            if (rawFallback is not null) rawFallback.Add(item);
            else ApplyDamage(item);
        }

        private void ApplyConfirmedDamage()
        {
            confirmedCursor = dutyDamage!.CopyCommittedEvents(confirmedCursor, confirmed);
            foreach (var item in confirmed) ApplyDamage(item);
        }

        private void FinishDamage()
        {
            if (dutyDamage is null) return;
            if (rawFallback is not null)
            {
                foreach (var item in rawFallback) ApplyDamage(item);
                rawFallback = null;
                return;
            }
            dutyDamage.PrepareFinalSnapshot();
            ApplyConfirmedDamage();
        }

        private void ApplyDamage(EffectiveDamageEvent item)
        {
            var owner = item.IsLimitBreak ? null : ResolvePlayerOwner(
                string.IsNullOrEmpty(item.OwnerId) ? item.SourceId : item.OwnerId, item.SourceName);
            if (owner is null && !item.IsLimitBreak ||
                !IsHostile(owner, ResolvePlayerOwner(item.TargetId, item.TargetName))) return;

            var acc = GetOrCreatePlayer(owner);
            acc.TotalDamage += item.Amount;
            acc.DamageHits++;
            if (item.Critical) acc.CriticalHits++;
            if (item.DirectHit) acc.DirectHits++;
            if (item.Critical && item.DirectHit) acc.CriticalDirectHits++;
            if (item.Amount > acc.HighestDamage)
            {
                acc.HighestDamage = item.Amount;
                acc.HighestDamageAction = item.AbilityName;
            }
            if (!string.IsNullOrWhiteSpace(item.TargetName) && !IsPlayerActorId(item.TargetId))
                enemyDamageReceived[item.TargetName] = enemyDamageReceived.GetValueOrDefault(item.TargetName) + item.Amount;

            if (owner is null)
            {
                detailTracker.ObserveFallbackDamage(ChineseCombatChatContext.LimitBreakActorName, item.AbilityName,
                    item.Amount, item.Critical, item.DirectHit);
                return;
            }
            detailTracker.ObserveEffectiveDamage(item, owner);
            raidDpsEstimator.ObserveEffectiveDamage(item, owner.CombatantId);
        }

        private void ObserveDeath(DateTimeOffset timestamp, string[] fields, int lineNumber)
        {
            if (fields.Length < 4)
            {
                return;
            }

            var victimId = NormalizeActorId(fields[2]);
            var victimName = fields[3].Trim();
            if (victimId.Length > 0 && !IsPlayerActorId(victimId)) return;
            var victim = ResolvePlayerOwner(victimId, victimName);
            if (victim is null)
            {
                return;
            }

            MarkCombatActivity(timestamp, lineNumber);
            var acc = GetOrCreatePlayer(victim);
            acc.Deaths++;
        }

        public ActEncounterSnapshot BuildLivePreviewSnapshot(DateTimeOffset currentTime, bool isActive)
        {
            if (!isActive) FinishDamage();
            return BuildSnapshotCore(currentTime, isActive);
        }

        public ImportedLogEncounter? Build(DateTimeOffset endTime, int endLineNumber, ImportedLogOutcome outcome)
        {
            FinishDamage();
            if (!hasMeaningfulCombat || players.Count == 0)
            {
                return null;
            }

            var effectiveEnd = endTime < firstCombatTime ? lastCombatTime : endTime;
            var snapshot = BuildSnapshotCore(effectiveEnd, isActive: false);
            if (snapshot.Combatants.Count == 0)
            {
                return null;
            }

            return new ImportedLogEncounter(
                encounterIndex,
                snapshot,
                outcome,
                startLineNumber,
                Math.Max(startLineNumber, endLineNumber),
                Math.Max(1, endLineNumber - startLineNumber + 1),
                contextHeaderLines)
            {
                DamageShares = damageShares,
                UseConfirmedDamage = dutyDamage?.HasActionConfirmation == true,
            };
        }

        private ActEncounterSnapshot BuildSnapshotCore(DateTimeOffset endTime, bool isActive)
        {
            var duration = endTime - firstCombatTime;
            if (duration < TimeSpan.FromSeconds(1))
            {
                duration = TimeSpan.FromSeconds(1);
            }

            var seconds = duration.TotalSeconds;
            var detail = detailTracker.BuildSnapshot(EncounterMode.DutyAttempt);
            var statsByPlayer = detail.TotalsByCombatant;
            foreach (var (id, stats) in statsByPlayer)
                if ((stats.TotalHealing > 0 || stats.TotalHealingTaken > 0) &&
                    identityByActorId.TryGetValue(id, out var identity))
                    GetOrCreatePlayer(identity);

            var duplicateNames = players.Values.Where(p => p.Identity is not null)
                .GroupBy(p => p.Identity!.Name, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var combatants = new List<ActCombatantSnapshot>(players.Count);
            foreach (var (id, acc) in players)
            {
                var player = acc.Identity;
                var dps = acc.TotalDamage / seconds;
                var rdps = player is null
                    ? dps
                    : raidDpsEstimator.ResolveRate(id, acc.TotalDamage, seconds) is > 0 and var estimatedRdps
                        ? estimatedRdps
                        : dps;
                statsByPlayer.TryGetValue(id, out var extraStats);
                var name = player is null ? id : duplicateNames.Contains(player.Name) ? player.DisplayName : player.Name;
                combatants.Add(new ActCombatantSnapshot(
                    id, name, player?.Job ?? string.Empty, player?.IsLocalPlayer == true,
                    acc.TotalDamage,
                    extraStats.TotalHealing,
                    acc.Deaths,
                    Dps: dps,
                    EncDps: dps,
                    ExtDps: dps,
                    DamageHits: acc.DamageHits,
                    CriticalHits: acc.CriticalHits,
                    CriticalDirectHits: acc.CriticalDirectHits,
                    Rdps: rdps,
                    DirectHits: acc.DirectHits,
                    HighestDamageAction: acc.HighestDamageAction,
                    HighestDamage: acc.HighestDamage,
                    PartyGroup: player?.PartyGroup ?? 0,
                    TotalDamageTaken: extraStats.TotalDamageTaken,
                    TotalHealingTaken: extraStats.TotalHealingTaken,
                    TotalOverheal: extraStats.TotalOverheal,
                    HealHits: extraStats.HealHits,
                    CriticalHeals: extraStats.CriticalHeals));
            }

            var enemyName = enemyDamageReceived.Count > 0
                ? enemyDamageReceived.OrderByDescending(static pair => pair.Value).First().Key
                : string.IsNullOrWhiteSpace(zoneName) ? "Imported Encounter" : zoneName;

            var stableId = CreateStableEncounterId(sourceIdentity, encounterIndex, firstCombatTime);
            return new ActEncounterSnapshot(
                stableId,
                firstCombatTime,
                isActive ? null : endTime,
                string.IsNullOrWhiteSpace(zoneName) ? enemyName : zoneName,
                enemyName,
                combatants)
            {
                TimeAnchor = isActive ? EncounterTimeAnchor.Frozen(firstCombatTime + duration) : null,
                CombatDuration = duration,
                EncounterMode = territoryId > 0 ? EncounterMode.DutyAttempt : EncounterMode.OpenWorld,
                TerritoryId = territoryId,
                PartyCapacity = Math.Max(combatants.Count(static c => !string.Equals(c.Name, ChineseCombatChatContext.LimitBreakActorName, StringComparison.OrdinalIgnoreCase)), 0),
                ActionSummaries = detail.ActionSummaries,
                DeathEvents = detail.DeathEvents,
            };
        }

        private void MarkCombatActivity(DateTimeOffset timestamp, int lineNumber)
        {
            if (!hasMeaningfulCombat)
            {
                firstCombatTime = timestamp;
                hasMeaningfulCombat = true;
            }
            if (timestamp > lastCombatTime)
            {
                lastCombatTime = timestamp;
            }
            if (lineNumber > lastCombatLineNumber)
            {
                lastCombatLineNumber = lineNumber;
            }
        }

        private PlayerAccumulator GetOrCreatePlayer(ActPlayerIdentity? player)
        {
            var id = player?.CombatantId ?? ChineseCombatChatContext.LimitBreakActorName;
            if (!players.TryGetValue(id, out var acc)) players[id] = acc = new(player);
            return acc;
        }

        private ActPlayerIdentity? ResolvePlayerOwner(string actorId, string actorName)
        {
            var resolvedId = actorId;
            if (!string.IsNullOrEmpty(actorId) && roster.Owners.TryGetValue(actorId, out var ownerId) && !string.IsNullOrEmpty(ownerId))
            {
                resolvedId = ownerId;
            }

            if (!string.IsNullOrEmpty(resolvedId) && identityByActorId.TryGetValue(resolvedId, out var byId))
            {
                return byId;
            }

            if (!string.IsNullOrEmpty(resolvedId) && IsPlayerActorId(resolvedId) &&
                uint.TryParse(resolvedId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var entityId))
            {
                var name = !string.IsNullOrWhiteSpace(actorName)
                    ? actorName
                    : roster.Names.GetValueOrDefault(resolvedId, resolvedId);
                var job = roster.Actors.TryGetValue(resolvedId, out var info) ? info.JobCode : string.Empty;
                var synthetic = new ActPlayerIdentity(name, resolvedId, job, IsLocalPlayer: false, IsDead: false)
                {
                    EntityId = entityId,
                    LogActorId = resolvedId,
                };
                identityByActorId[resolvedId] = synthetic;
                RegisterName(name, synthetic);
                return synthetic;
            }

            if (string.IsNullOrEmpty(actorId) && !string.IsNullOrWhiteSpace(actorName) && identityByName.TryGetValue(actorName, out var byName))
            {
                return byName;
            }

            return null;
        }

        private void RebuildIdentityLookup()
        {
            identityByActorId.Clear();
            identityByName.Clear();
            foreach (var identity in identities)
            {
                var hexId = identity.CombatantId;
                identityByActorId[hexId] = identity;
                if (players.TryGetValue(hexId, out var player)) player.Identity = identity;
                RegisterName(identity.Name, identity);
                if (identity.World.Length != 0) RegisterName(identity.DisplayName, identity);
            }
        }

        private void RegisterName(string name, ActPlayerIdentity identity)
        {
            // A name shared by several players cannot resolve an event with no actor ID.
            if (!identityByName.TryAdd(name, identity) && identityByName[name]?.EntityId != identity.EntityId)
                identityByName[name] = null;
        }
    }

    internal sealed record ActorInfo(string JobCode, string World);

    private sealed class PlayerAccumulator(ActPlayerIdentity? identity)
    {
        public ActPlayerIdentity? Identity { get; set; } = identity;
        public long TotalDamage { get; set; }
        public int DamageHits { get; set; }
        public int CriticalHits { get; set; }
        public int DirectHits { get; set; }
        public int CriticalDirectHits { get; set; }
        public long HighestDamage { get; set; }
        public string HighestDamageAction { get; set; } = string.Empty;
        public int Deaths { get; set; }
    }

    internal static bool IsPlayerActorId(string actorId)
        => uint.TryParse(actorId, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) &&
           value >= 0x10000000 &&
           value < 0x20000000;

    internal static string NormalizeActorId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return uint.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed)
            ? parsed.ToString("X8", CultureInfo.InvariantCulture)
            : trimmed.ToUpperInvariant();
    }

    private static string FormatActorId(uint entityId)
        => entityId.ToString("X8", CultureInfo.InvariantCulture);

    private static Guid CreateStableEncounterId(string sourceIdentity, int index, DateTimeOffset startTime)
    {
        var input = $"{sourceIdentity}|{index}|{startTime.UtcTicks}";
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
    }
}
