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
    internal IReadOnlyDictionary<int, List<PeriodicDamageShare>> DamageShares { get; init; } =
        new Dictionary<int, List<PeriodicDamageShare>>();
    internal bool UseConfirmedDamage { get; init; }
    // The next zone or duty starts outside the replay range but can supply this pull's end time.
    internal string? ClosingBoundary { get; init; }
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
        IReadOnlySet<uint>? dutyDamageTerritories = null,
        Func<uint, bool>? isWeaponskillAction = null, IReadOnlySet<uint>? hammerActions = null)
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
            using var parser = new LogStreamParser(fullPath, resolveStatusName, isLimitBreakAction, dutyDamageTerritories, isWeaponskillAction, hammerActions);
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
        IReadOnlySet<uint>? dutyDamageTerritories = null,
        Func<uint, bool>? isWeaponskillAction = null, IReadOnlySet<uint>? hammerActions = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        using var parser = new LogStreamParser(virtualName, resolveStatusName, isLimitBreakAction, dutyDamageTerritories, isWeaponskillAction, hammerActions);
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
                        if (index == encounter.EndLineNumber && encounter.ClosingBoundary is { } boundary)
                            writer.WriteLine(boundary);
                        index++;
                        if (marked && index > encounter.EndLineNumber) break;
                    }
                    if (index <= encounter.EndLineNumber) throw new InvalidDataException("日志已变更，请重新导入。");
                }
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staging, destinationFilePath, overwrite: true);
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
        if (!ParsedLogLine.TryHeader(line, out _, out timestamp))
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
        private readonly PeriodicEffectTracker prePullRegens = PeriodicEffectTracker.Healing();
        private readonly Dictionary<(string Status, string Source, string Target), (DateTimeOffset End, string Line)> prepull = [];
        private readonly Func<uint, bool>? isWeaponskillAction;
        private readonly IReadOnlySet<uint>? hammerActions;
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
        private bool dutyInCombat;

        private readonly record struct OpeningLine(int Number, DateTimeOffset Time, string Raw, string[] Fields);

        public LogStreamParser(string sourceIdentity, Func<uint, string?>? resolveStatusName,
            Func<uint, string, bool>? isLimitBreakAction, IReadOnlySet<uint>? dutyDamageTerritories,
            Func<uint, bool>? isWeaponskillAction, IReadOnlySet<uint>? hammerActions)
        {
            this.sourceIdentity = sourceIdentity;
            this.resolveStatusName = resolveStatusName;
            this.isLimitBreakAction = isLimitBreakAction;
            this.isWeaponskillAction = isWeaponskillAction;
            this.hammerActions = hammerActions;
            this.dutyDamageTerritories = dutyDamageTerritories;
        }

        public void ProcessLine(int lineNumber, string rawLine)
        {
            if (!ParsedLogLine.TryHeader(rawLine, out var header, out var timestamp)) return;
            if (header is not ("01" or "02" or "03" or "11" or "20" or "21" or "22" or "24" or "25"
                or "26" or "30" or "33" or "37" or "38" or "260") ||
                header is "38" && opening.Count == 0 && !periodicDamage.Effects.AwaitingSnapshot(timestamp))
            {
                if (header is "38") active?.ObserveStatusHp(timestamp, rawLine);
                active?.AdvanceLineNumber(lineNumber);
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
            // Joining an active duty can deliver attacks before ChangeZone. A repeated
            // header for the current duty must not split an uninterrupted opening.
            var zone = opening.FindIndex(static line => line.Fields[0] == "01");
            if (zone > 0 && ConfirmsOpening(zone, out var sameDuty))
            {
                if (!sameDuty) Accept(opening[zone]);
                opening.RemoveAt(zone);
                for (var i = zone; !sameDuty && i < opening.Count;)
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

        private bool ConfirmsOpening(int zone, out bool sameDuty)
        {
            sameDuty = false;
            var change = opening[zone].Fields;
            var index = opening.FindIndex(0, zone, static line => line.Fields[0] is "21" or "22");
            if (index < 0) return false;
            var action = opening[index].Fields;
            if (action.Length <= 44 || (index > 0 && opening[0].Fields[2] != action[6])) return false;
            if (change.Length < 4 || !uint.TryParse(change[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ||
                dutyDamageTerritories?.Contains(id) != true || string.IsNullOrWhiteSpace(action[44])) return false;
            sameDuty = id == currentTerritoryId;
            var inCombat = false;
            for (var i = 1; i < opening.Count; i++)
            {
                var fields = opening[i].Fields;
                if (fields[0] == "01" && i != zone || fields[0] == "33" ||
                    fields[0] == "260" && fields.Length >= 4 && fields[2] == "0" && fields[3] == "0") break;
                if (i < zone && fields[0] == "260" && fields.Length >= 4 && fields[2] == "1") inCombat = true;
                // Distant targets can lack EffectResult until they enter view.
                if (sameDuty && inCombat && i > zone && fields[0] is "21" or "22" && fields.Length > 6 &&
                    ParsedLogLine.FullActorIdOrZero(action[6]) is not (0 or 0xE0000000) &&
                    fields[6].Equals(action[6], StringComparison.OrdinalIgnoreCase) &&
                    IsMeaningfulCombatTrigger(fields[0], fields)) return true;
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
            // ACT can stay in combat for several seconds after a clear. Stop at a new
            // attack or a bounded timeout if the combat-end line is missing.
            if (active?.ClearedAt is { } clear &&
                (timestamp - clear > TimeSpan.FromSeconds(10) || IsMeaningfulCombatTrigger(type, fields)))
                FinalizeActive(clear, lineNumber - 1, ImportedLogOutcome.Cleared);

            switch (type)
            {
                case "01":
                    if (dutyInCombat && active is { ClearedAt: null } && fields.Length >= 4 &&
                        uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var zone) &&
                        zone == currentTerritoryId && timestamp - active.LastCombatTime <= IdleEncounterSplitGap)
                    {
                        // An in-duty teleport can repeat ChangeZone without ending combat.
                        lastZoneLine = rawLine;
                        active.AdvanceLineNumber(lineNumber);
                        break;
                    }
                    FinalizeActive(timestamp, lineNumber - 1, ImportedLogOutcome.Unknown, closingBoundary: rawLine);
                    prePullRegens.Clear();
                    prepull.Clear();
                    periodicDamage.Reset();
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
                        if (active is not null)
                        {
                            includedActors.Add(actorId);
                            // The pet spawned during this pull, but its owner may only be in the previous header.
                            if (roster.Owners.OwnerOf(actorId) is { Length: > 0 } owner) IncludeActor(owner);
                        }
                        actorAddLineById[actorId] = rawLine;
                        identitiesChanged |= IsPlayerActorId(actorId);
                    }
                    active?.ObserveFields(timestamp, fields, lineNumber);
                    break;

                case "11":
                    roster.Observe(type, fields);
                    lastPartyListLine = rawLine;
                    identitiesChanged = true;
                    active?.ObserveFields(timestamp, fields, lineNumber);
                    break;

                case "33":
                    if (fields.Length >= 4)
                    {
                        var command = fields[3].Trim();
                        if (command is "40000003" or "40000005" or "40000010" or "40000006")
                        {
                            prePullRegens.Clear();
                            prepull.Clear();
                            periodicDamage.Reset();
                            active?.ObserveFields(timestamp, fields, lineNumber);
                            var outcome = command == "40000003" ? ImportedLogOutcome.Cleared : ImportedLogOutcome.Wipe;
                            if (outcome == ImportedLogOutcome.Cleared && dutyInCombat && active is not null) return;
                            FinalizeActive(timestamp, lineNumber, outcome);
                            return;
                        }
                        if (command == "40000001")
                        {
                            FinalizeActive(timestamp, lineNumber - 1, ImportedLogOutcome.Unknown, closingBoundary: rawLine);
                        }
                    }
                    active?.ObserveFields(timestamp, fields, lineNumber);
                    break;

                case "260":
                    if (fields.Length >= 4 &&
                        fields[2].Trim() == "0" &&
                        fields[3].Trim() == "0")
                    {
                        active?.ObserveFields(timestamp, fields, lineNumber);
                        FinalizeActive(timestamp, lineNumber, ImportedLogOutcome.Unknown, combatEnded: true);
                        return;
                    }
                    if (IsDuty && fields.Length >= 4 && fields[2] == "1")
                    {
                        dutyInCombat = true;
                        active ??= BeginEncounter(timestamp, lineNumber);
                    }
                    active?.ObserveFields(timestamp, fields, lineNumber);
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

                case "38":
                    active?.ObserveFields(timestamp, fields, lineNumber);
                    if (active is not null &&
                        periodicDamage.Effects.RecoverSnapshot(timestamp, fields, resolveStatusName) is { } recovered)
                    {
                        foreach (var share in recovered.Shares) IncludeActor(share.SourceId);
                        active.RecoverPeriodicDamage(recovered.Tick, recovered.Shares, lineNumber);
                    }
                    return;

                default:
                    active?.AdvanceLineNumber(lineNumber);
                    break;
            }
            if (type is "26" or "30" or "25") periodicDamage.Effects.Observe(timestamp, fields, rawLine);
            if (type != "24") periodicDamage.Observe(timestamp, rawLine);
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
                    if (type is "26" or "30" or "25" || IsDuty && IsHealing(type, fields))
                    {
                        preCombatHeals.Enqueue(new(lineNumber, timestamp, rawLine, fields));
                        TrimHeals(timestamp);
                    }
                    return;
                }

                active = BeginEncounter(timestamp, lineNumber);
            }

            else if (identitiesChanged)
            {
                active.RefreshContext();
            }

            identitiesChanged = false;
            CaptureParticipants(type, fields);
            if (type == "24" && IsSharedDamageTick(fields))
            {
                if (periodicDamage.ReadShares(timestamp, rawLine, fields[2]) is { } shares)
                    active.SetDamageShares(lineNumber, shares);
                else
                    periodicDamage.Effects.AwaitSnapshot(timestamp, fields, active.HpBeforeTick(fields), lineNumber);
            }
            else if (type == "24") periodicDamage.Effects.ObserveConcurrentHeal(timestamp, fields);
            active.ObserveFields(timestamp, fields, lineNumber);
        }

        private ActiveEncounterBuilder BeginEncounter(DateTimeOffset timestamp, int lineNumber)
        {
            // The first hit and the combat flag can arrive in either order.
            TrimHeals(timestamp);
            var (first, contextTime) = preCombatHeals.TryPeek(out var heal)
                ? (heal.Number, heal.Time) : (lineNumber, timestamp);
            var builder = new ActiveEncounterBuilder(sourceIdentity, nextEncounterIndex, currentTerritoryId,
                currentZoneName, timestamp, first, CaptureContextHeaderLines(contextTime), roster,
                resolveStatusName, isLimitBreakAction, useConfirmedDamage: IsDuty,
                isWeaponskillAction: isWeaponskillAction, hammerActions: hammerActions);
            prePullRegens.Clear();
            prepull.Clear();
            while (preCombatHeals.TryDequeue(out var item))
            {
                CaptureParticipants(item.Fields[0], item.Fields);
                builder.ObserveFields(item.Time, item.Fields, item.Number);
            }
            return builder;
        }

        private void TrimHeals(DateTimeOffset timestamp)
        {
            // Preserve changes after the first buffered heal in wire order. Applying a
            // later status removal first would orphan the preceding tick.
            while (preCombatHeals.TryPeek(out var item) &&
                   (item.Fields[0] is "26" or "30" or "25" ||
                    timestamp - item.Time > EncounterDetailTracker.PreEncounterRawLineLifetime || preCombatHeals.Count > 1024))
            {
                preCombatHeals.Dequeue();
                var fields = item.Fields;
                if (fields.Length >= 9 && fields[0] is "26" or "30")
                {
                    var key = (fields[2], fields[5], fields[7]);
                    if (fields[0] == "30") prepull.Remove(key);
                    else if (double.TryParse(fields[4], CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
                        prepull[key] = (item.Time.AddSeconds(Math.Min(600, seconds)), item.Raw);
                }
                prePullRegens.Observe(item.Time, item.Fields, item.Raw);
            }
        }

        private static bool IsHealing(string type, string[] fields)
        {
            // Only the detail tracker can resolve pooled heals on pets and other NPCs.
            if (type == "24") return fields.Length >= 19 && fields[4] == "HoT";
            if (type is not ("21" or "22") || fields.Length < 10) return false;
            for (var i = 8; i + 1 < Math.Min(24, fields.Length); i += 2)
                if (FfxivActionEffectDecoder.TryDecode(fields[i], fields[i + 1], out var effect) &&
                    effect.IsHealing && effect.Amount > 0)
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

                var targetId = NormalizeActorId(fields[6]);
                var sourceOwned = IsPlayerAction(fields);
                var targetOwned = IsPlayerOrOwnedPet(targetId);
                if (!sourceOwned && !targetOwned)
                {
                    return false;
                }

                for (var i = 8; i + 1 < Math.Min(24, fields.Length); i += 2)
                {
                    if (FfxivActionEffectDecoder.TryDecode(fields[i], fields[i + 1], out var effect) &&
                        effect.IsOutgoingDamage && effect.Amount > 0)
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

        private bool IsPlayerAction(string[] fields)
            => IsPlayerActorId(fields[2]) ||
               roster.Owners.ResolveActionOwner(fields[2], DecodedNetworkAction.ReadInlineOwner(fields)).Length != 0;

        private bool IsPlayerOrOwnedPet(string actorId) => IsPlayerActorId(roster.Owners.CreditTo(actorId));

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

            foreach (var memberId in roster.Party.Keys)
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

            foreach (var id in actorAddLineById.Keys.Where(IsPlayerActorId)) IncludeActor(id);
            foreach (var header in prePullRegens.Headers(timestamp).Concat(periodicDamage.Effects.Headers(timestamp))
                         .Concat(prepull.Values.Where(x => x.End > timestamp).Select(x => x.Line)).Distinct())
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
            if (type is "21" or "22" && DecodedNetworkAction.ReadInlineOwner(fields) is { } owner)
                IncludeActor(owner);
        }

        private void IncludeActor(string rawId)
        {
            var id = rawId.Length == 8 ? rawId : NormalizeActorId(rawId);
            if (!includedActors.Add(id)) return;
            if (roster.Owners.OwnerOf(id) is { Length: > 0 } owner) IncludeActor(owner);
            if (actorAddLineById.TryGetValue(id, out var header)) headers.Add(header);
        }

        private void FinalizeActive(DateTimeOffset endTime, int endLineNumber, ImportedLogOutcome outcome,
            bool combatEnded = false, string? closingBoundary = null)
        {
            dutyInCombat = false;
            if (active?.ClearedAt is { } clear)
            {
                // Only a combat-end signal can extend elapsed time beyond a clear.
                if (!combatEnded || endTime < clear) endTime = clear;
                outcome = ImportedLogOutcome.Cleared;
                closingBoundary = null;
            }
            preCombatHeals.Clear();
            periodicDamage.Effects.ClearPending();
            if (active is null)
            {
                return;
            }

            if (identitiesChanged) active.RefreshContext();
            var built = active.Build(endTime, Math.Max(active.StartLineNumber, endLineNumber), outcome);
            active = null;
            if (built is not null)
            {
                completed.Add(closingBoundary is null ? built : built with { ClosingBoundary = closingBoundary });
                nextEncounterIndex++;
            }
        }
    }

    internal sealed class LogActors
    {
        internal string PrimaryId { get; private set; } = string.Empty;
        internal readonly Dictionary<string, ActorInfo> Actors = new(StringComparer.OrdinalIgnoreCase);
        internal readonly ActorOwnership Owners = new();
        internal readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, int> Party = new(StringComparer.OrdinalIgnoreCase);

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
                if (fields.Length < 4 || !int.TryParse(fields[2], CultureInfo.InvariantCulture, out var count) || count <= 0)
                    return null;
                // PartyList counts the local party. Alliance IDs follow it before the checksum.
                var localCount = Math.Min(count, 8);
                var slots = Math.Min(24, Math.Max(fields.Length - 4, Math.Min(count, fields.Length - 3)));
                for (var i = 0; i < slots; i++)
                {
                    var member = ParsedLogLine.FullActorIdOrZero(fields[3 + i]);
                    if (!ActorOwnership.IsPlayer(member)) continue;
                    Party.TryAdd(ParsedLogLine.FormatActorId(member), i < localCount ? 1 : Math.Min(3, 2 + (i - localCount) / 8));
                }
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
                Owners.ObserveSpawn(fields);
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
            var named = name.Length != 0 && Names.TryAdd(id, name);
            if (Actors.ContainsKey(id)) return named;
            Actors.Add(id, new ActorInfo(string.Empty, string.Empty));
            return true;
        }

        internal List<ActPlayerIdentity> Identities()
        {
            var result = new List<ActPlayerIdentity>();
            var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in Party.Keys.Prepend(PrimaryId).Concat(Actors.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!IsPlayerActorId(id)) continue;
                var actor = Actors.GetValueOrDefault(id);
                var player = new ActPlayerIdentity(Names.GetValueOrDefault(id, id), actor?.World ?? string.Empty,
                    actor?.JobCode ?? string.Empty, id == PrimaryId, IsDead: false)
                {
                    LogActorId = id.ToUpperInvariant(),
                    EntityId = uint.Parse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    PartyGroup = Party.GetValueOrDefault(id),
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
        private readonly int startLineNumber;
        private readonly IReadOnlyList<string> contextHeaderLines;
        private readonly EncounterDetailTracker detailTracker;
        private readonly Func<uint, string, bool>? isLimitBreakAction;
        private readonly EncounterDurationTracker durationTracker = new();
        private readonly RaidDpsEstimator raidDpsEstimator;
        private readonly Dictionary<string, PlayerAccumulator> players = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> enemyDamageReceived = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, List<PeriodicDamageShare>> damageShares = [];
        private readonly IReadOnlyDictionary<int, List<PeriodicDamageShare>>? replayShares;
        private readonly EffectiveDamageLedger? dutyDamage;
        private readonly List<EffectiveDamageEvent> confirmed = [];
        private List<EffectiveDamageEvent>? rawFallback;
        private int confirmedCursor;
        private IReadOnlyList<ActPlayerIdentity> identities;
        private readonly List<ActPlayerIdentity> party = [];
        private readonly Dictionary<string, int> groupsInPull = new(StringComparer.OrdinalIgnoreCase);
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
            IReadOnlyDictionary<int, List<PeriodicDamageShare>>? replayShares = null,
            bool useConfirmedDamage = false,
            Func<uint, bool>? isWeaponskillAction = null, IReadOnlySet<uint>? hammerActions = null)
        {
            this.replayShares = replayShares;
            this.isLimitBreakAction = isLimitBreakAction;
            this.sourceIdentity = sourceIdentity;
            this.encounterIndex = encounterIndex;
            this.territoryId = territoryId;
            this.zoneName = zoneName;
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
            raidDpsEstimator = new RaidDpsEstimator(isWeaponskillAction, hammerActions);
            foreach (var header in contextHeaderLines)
                if (header.StartsWith("03|", StringComparison.Ordinal)) raidDpsEstimator.ObserveNetworkLine(startTime, header);
            raidDpsEstimator.StartEncounter(startTime);
            durationTracker.StartEncounter(startTime, identities, confirmActionDamage: !useConfirmedDamage);
            if (useConfirmedDamage)
            {
                dutyDamage = new EffectiveDamageLedger(IsHostileTarget, isLimitBreakAction, resolveStatusName);
                dutyDamage.StartEncounter(identities, roster.Owners);
                // Some ACT exports lack EffectResult. Keep raw hits until the first matching result.
                if (replayShares is null) rawFallback = [];
            }
            foreach (var header in contextHeaderLines)
                if (header.StartsWith("26|", StringComparison.Ordinal) &&
                    TryParseLogLineHeader(header, out _, out var applied, out var fields))
                    ObserveFields(applied, fields, startLineNumber);
        }

        public int StartLineNumber => startLineNumber;
        public DateTimeOffset LastCombatTime => lastCombatTime;
        public int LastCombatLineNumber => lastCombatLineNumber;
        public int LastLineNumber => lastLineNumber;
        public bool HasMeaningfulCombat => hasMeaningfulCombat;
        internal DateTimeOffset? ClearedAt { get; private set; }

        public void RefreshContext()
        {
            identities = roster.Identities();
            RebuildIdentityLookup();
        }

        public void AdvanceLineNumber(int lineNumber)
            => lastLineNumber = Math.Max(lastLineNumber, lineNumber);

        internal void ObserveStatusHp(DateTimeOffset timestamp, string rawLine)
            => dutyDamage?.ObserveStatusHp(timestamp, rawLine);

        internal long? HpBeforeTick(string[] fields)
            => dutyDamage?.HpBeforeTick(fields) ?? ParsedLogLine.ParseDecimalLong(fields[7]);

        public void ObserveFields(DateTimeOffset timestamp, string[] fields, int lineNumber)
        {
            AdvanceLineNumber(lineNumber);
            if (fields.Length >= 4 && fields[0] == "33" && fields[3].Trim() == "40000003")
                ClearedAt ??= timestamp;

            var line = new ParsedLogLine(timestamp, fields);
            if (fields.Length >= 2 && fields[0] is "21" or "22" or "24" or "25")
            {
                var learned = roster.LearnPlayer(fields, 2);
                if (fields[0] != "25") learned |= roster.LearnPlayer(fields, fields[0] == "24" ? 17 : 6);
                if (line.Action is { InlineOwnerId: not null } action && !roster.Owners.IsCompanion(action.SourceId))
                    learned |= roster.LearnPlayer(fields, DecodedNetworkAction.OwnerField);
                if (learned) RefreshContext();
            }
            else if (fields.Length >= 9 && fields[0] == "26")
            {
                if (roster.LearnPlayer(fields, 5) | roster.LearnPlayer(fields, 7)) RefreshContext();
            }
            durationTracker.Observe(line, identities);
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
                    ObserveAbility(line, lineNumber);
                    break;
                case "24":
                    ObservePeriodicDamage(timestamp, fields, lineNumber);
                    break;
                case "25":
                    ObserveDeath(timestamp, fields, lineNumber);
                    break;
            }
        }

        private bool IsHostileTarget(string source, string target)
            => ParserScopePolicy.IsHostileTarget(source, target, party);

        private bool IsHostile(ActPlayerIdentity? owner, ActPlayerIdentity? target)
            => target is null || owner is not null && IsHostileTarget(owner.CombatantId, target.CombatantId);

        private void ObserveAbility(in ParsedLogLine line, int lineNumber)
        {
            if (line.Action is not { } action) return;
            if (action.DamageHitCount > 0) ObserveDirection(line, lineNumber, action, counter: false);
            if (action.HasCounter) ObserveDirection(line, lineNumber, action, counter: true);
        }

        private void ObserveDirection(in ParsedLogLine line, int lineNumber, DecodedNetworkAction action, bool counter)
        {
            var damage = action.ResolveDamage(line.Fields, roster.Owners, counter);
            var timestamp = line.Timestamp;
            var sourceId = damage.SourceId;
            var sourceName = damage.SourceName.Trim();
            var actionName = damage.ActionName.Trim();
            var targetId = damage.Target.TargetId;
            var targetName = damage.TargetName.Trim();
            var owner = damage.OwnerId is { Length: > 0 } ownerId
                ? ResolvePlayerOwner(ownerId, string.Empty)
                : ResolvePlayerOwner(sourceId, sourceName);
            var targetPlayer = ResolvePlayerOwner(targetId, targetName);
            var isLimitBreak = !counter && (isLimitBreakAction?.Invoke(damage.ActionId ?? 0, actionName) == true ||
                               string.Equals(sourceName, ChineseCombatChatContext.LimitBreakActorName, StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(sourceId, "E0000000", StringComparison.OrdinalIgnoreCase) &&
                               actionName.Contains("Limit", StringComparison.OrdinalIgnoreCase));

            if ((owner is not null || isLimitBreak) && IsHostile(owner, targetPlayer))
            {
                MarkCombatActivity(timestamp, lineNumber);
                if (dutyDamage is not null && rawFallback is null) return;
                foreach (var hit in action.Effects)
                {
                    if (!hit.IsOutgoingDamage || hit.IsCounter != counter) continue;
                    QueueRawDamage(new(timestamp, sourceId, sourceName, owner?.CombatantId ?? string.Empty,
                        targetId, targetName, string.IsNullOrWhiteSpace(actionName) ? "Attack" : actionName,
                        hit.Amount, hit.Critical, hit.DirectHit, IsPeriodic: false, isLimitBreak));
                }
            }
            else if (targetPlayer is not null && owner is null)
            {
                MarkCombatActivity(timestamp, lineNumber);
                GetOrCreatePlayer(targetPlayer);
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
                if (!(replayShares ?? damageShares).TryGetValue(lineNumber, out var shares)) return;
                dutyDamage?.AttachPeriodicShares(timestamp, targetId, shares);
                var split = new PeriodicDamageSplit(amount, shares.Sum(static share => share.Weight));
                foreach (var share in shares)
                {
                    CreditPeriodicDamage(timestamp, lineNumber, targetId, targetName,
                        share.SourceId, share.SourceName, split.Take(share.Weight), share.Action,
                        share.Critical, share.DirectHit);
                }
                return;
            }

            CreditPeriodicDamage(timestamp, lineNumber, targetId, targetName,
                NormalizeActorId(fields[17]), fields[18].Trim(), amount, "DoT", false, false);
        }

        internal void SetDamageShares(int lineNumber, List<PeriodicDamageShare> shares)
            => damageShares.Add(lineNumber, shares);

        internal void RecoverPeriodicDamage(PeriodicEffectTracker.PendingTick tick, List<PeriodicDamageShare> shares, int statusLine)
        {
            SetDamageShares(tick.Line, shares);
            ObservePeriodicDamage(tick.Time, tick.Fields, tick.Line);
            lastCombatLineNumber = Math.Max(lastCombatLineNumber, statusLine);
        }

        private void CreditPeriodicDamage(DateTimeOffset timestamp, int lineNumber, string targetId, string targetName,
            string sourceId, string sourceName, long amount, string action, bool critical, bool direct)
        {
            var owner = ResolvePlayerOwner(sourceId, sourceName);
            var targetPlayer = ResolvePlayerOwner(targetId, targetName);

            if (owner is null || !IsHostile(owner, targetPlayer) || amount <= 0) return;
            MarkCombatActivity(timestamp, lineNumber);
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
            // Both paths checked the target when the action occurred, before roster changes.
            if (owner is null && !item.IsLimitBreak) return;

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
            // HPS uses elapsed time. Damage rates stop at the clear even if healing continues.
            var damageEnd = ClearedAt is { } clear && clear < endTime ? clear : endTime;
            var duration = damageEnd - firstCombatTime;
            // Import starts at the action, before its EffectResult confirmation.
            var first = durationTracker.ConfirmedDamageWindow.First;
            if (dutyDamage?.HasActionConfirmation == true && first >= firstCombatTime && damageEnd > first)
            {
                var measured = durationTracker.ResolveDamageMetricDurationSeconds(damageEnd, useObservedDamageEnd: false);
                duration = first - firstCombatTime + TimeSpan.FromSeconds(measured);
            }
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
                var transfers = player == null ? new RaidTransfers([]) : raidDpsEstimator.ResolveTransfers(player);
                combatants.Add(transfers.Apply(new ActCombatantSnapshot(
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
                    PartyGroup: groupsInPull.GetValueOrDefault(id),
                    TotalDamageTaken: extraStats.TotalDamageTaken,
                    TotalHealingTaken: extraStats.TotalHealingTaken,
                    TotalOverheal: extraStats.TotalOverheal,
                    HealHits: extraStats.HealHits,
                    CriticalHeals: extraStats.CriticalHeals), seconds,
                    durationTracker.ResolveActorActiveTimeSeconds(id), (endTime - firstCombatTime).TotalSeconds));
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
                TimeAnchor = isActive ? EncounterTimeAnchor.Frozen(endTime > damageEnd ? endTime : firstCombatTime + duration) : null,
                CombatDuration = duration,
                EncounterMode = territoryId > 0 ? EncounterMode.DutyAttempt : EncounterMode.OpenWorld,
                TerritoryId = territoryId,
                ParserContext = groupsInPull.TryGetValue(roster.PrimaryId, out var localGroup)
                    ? new ParserScopeContext(groupsInPull.Values.Any(group => group != localGroup)
                        ? ParserScope.Alliance : groupsInPull.Count > 1 ? ParserScope.Party : ParserScope.Self,
                        localGroup, groupsInPull.Keys.ToArray())
                    : null,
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
            var resolvedId = roster.Owners.CreditTo(actorId);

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
            party.Clear();
            foreach (var identity in identities)
            {
                if (identity.IsLocalPlayer || identity.PartyGroup != 0) party.Add(identity);
                var hexId = identity.CombatantId;
                if (identity.PartyGroup != 0) groupsInPull.TryAdd(hexId, identity.PartyGroup);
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
           ActorOwnership.IsPlayer(value);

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

    private static Guid CreateStableEncounterId(string sourceIdentity, int index, DateTimeOffset startTime)
    {
        var input = $"{sourceIdentity}|{index}|{startTime.UtcTicks}";
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(input));
        return new Guid(hash);
    }
}
