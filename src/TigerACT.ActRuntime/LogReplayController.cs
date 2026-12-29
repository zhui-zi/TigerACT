using System.Diagnostics;

namespace TigerACT.ActRuntime;

public enum LogReplayState
{
    Idle = 0,
    Playing = 1,
    Paused = 2,
    Completed = 3,
    Stopped = 4,
    Error = 5,
}

public sealed record LogReplayOptions(
    double Speed = 1.0,
    bool DispatchToOverlays = true,
    bool DispatchToExternalHosts = false,
    bool UpdateLiveMeter = true,
    bool RebaseTimestamps = true,
    bool StopOnLiveCombat = true);

public sealed record LogReplayStatus(
    LogReplayState State,
    string FileName,
    string EncounterTitle,
    int CurrentLineIndex,
    int TotalLines,
    TimeSpan Elapsed,
    TimeSpan TotalDuration,
    double Speed,
    string LastLinePreview,
    string? ErrorMessage = null)
{
    public static LogReplayStatus Empty { get; } = new(
        LogReplayState.Idle,
        string.Empty,
        string.Empty,
        0,
        0,
        TimeSpan.Zero,
        TimeSpan.Zero,
        1.0,
        string.Empty);

    public double ProgressFraction => TotalLines <= 0
        ? 0
        : Math.Clamp((double)CurrentLineIndex / TotalLines, 0.0, 1.0);
}

/// <summary>
/// Replays historical ACT Network_*.log encounters at configurable speed into OverlayPlugin,
/// Cactbot, external Host plugins, and/or live meter preview without touching active disk logs.
/// </summary>
public sealed class LogReplayController : IDisposable
{
    private static readonly TimeSpan MaximumSingleStepWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MeterPreviewRefreshInterval = TimeSpan.FromMilliseconds(220);

    private readonly Action<DateTimeOffset, string, bool, bool> dispatchLine;
    private readonly Action<ActEncounterSnapshot>? onLivePreviewUpdated;
    private readonly Action? onReplayCleared;
    private readonly Func<uint, string?>? resolveStatusName;
    private readonly Func<uint, string, bool>? isLimitBreakAction;
    private readonly Action? onOverlayDispatchEnded;
    private readonly Action? onHostDispatchEnded;
    private int hostDispatchers;

    public bool IsDispatchingToHosts => Volatile.Read(ref hostDispatchers) != 0;
    private readonly object syncRoot = new();

    private CancellationTokenSource? activeCts;
    private CancellationToken? overlayOwner;
    private Task activeTask = Task.CompletedTask;
    private LogReplayStatus status = LogReplayStatus.Empty;
    private bool paused;
    private double playbackSpeed = 1.0;
    private string? activeSourcePath;
    private ImportedLogEncounter? activeEncounter;
    private LogReplayOptions activeOptions = new();
    private bool disposed;

    public LogReplayController(
        Action<DateTimeOffset, string, bool, bool> dispatchLine,
        Action<ActEncounterSnapshot>? onLivePreviewUpdated = null,
        Action? onReplayCleared = null,
        Func<uint, string?>? resolveStatusName = null,
        Action? onOverlayDispatchEnded = null,
        Func<uint, string, bool>? isLimitBreakAction = null,
        Action? onHostDispatchEnded = null)
    {
        this.dispatchLine = dispatchLine ?? throw new ArgumentNullException(nameof(dispatchLine));
        this.onLivePreviewUpdated = onLivePreviewUpdated;
        this.onReplayCleared = onReplayCleared;
        this.resolveStatusName = resolveStatusName;
        this.isLimitBreakAction = isLimitBreakAction;
        this.onOverlayDispatchEnded = onOverlayDispatchEnded;
        this.onHostDispatchEnded = onHostDispatchEnded;
    }

    // A replay that fed overlays may have switched their zone and player to the old log's;
    // however it ends (finished, stopped, failed), they get the live ones back.
    private void EndOverlayDispatch(LogReplayOptions options)
    {
        if (!options.DispatchToOverlays)
        {
            return;
        }

        try
        {
            onOverlayDispatchEnded?.Invoke();
        }
        catch
        {
            // Restoring is best effort; the next real zone change fixes the overlays anyway.
        }
    }

    public LogReplayStatus Status
    {
        get
        {
            lock (syncRoot)
            {
                return status;
            }
        }
    }

    public bool IsRunning
    {
        get
        {
            var current = Status.State;
            return current is LogReplayState.Playing or LogReplayState.Paused;
        }
    }

    public bool StopOnLiveCombat
    {
        get
        {
            lock (syncRoot)
            {
                return activeOptions.StopOnLiveCombat;
            }
        }
    }

    public void Start(
        string sourceLogPath,
        ImportedLogEncounter encounter,
        LogReplayOptions options,
        int startOffsetLines = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLogPath);
        ArgumentNullException.ThrowIfNull(encounter);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(disposed, this);

        StartReplay(sourceLogPath, Path.GetFileName(sourceLogPath), encounter, options, startOffsetLines,
            token => ReadEncounterLines(sourceLogPath, encounter.StartLineNumber, encounter.EndLineNumber, token));
    }

    public void StartFromLines(
        IReadOnlyList<string> allLines,
        ImportedLogEncounter encounter,
        LogReplayOptions options,
        string virtualName = "memory.log",
        int startOffsetLines = 0)
    {
        ArgumentNullException.ThrowIfNull(allLines);
        ArgumentNullException.ThrowIfNull(encounter);
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(disposed, this);

        StartReplay(null, virtualName, encounter, options, startOffsetLines, token =>
        {
            var lines = new List<string>(Math.Max(1, encounter.LineCount));
            for (var i = encounter.StartLineNumber; i <= encounter.EndLineNumber && i < allLines.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                lines.Add(allLines[i]);
            }
            return lines;
        });
    }

    private void StartReplay(string? path, string label, ImportedLogEncounter encounter, LogReplayOptions options,
        int offset, Func<CancellationToken, IReadOnlyList<string>> readLines)
    {
        lock (syncRoot)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            CancelCurrentUnsafe();
            activeCts = new CancellationTokenSource();
            var token = activeCts.Token;
            if (options.DispatchToOverlays) overlayOwner = token;
            paused = false;
            playbackSpeed = NormalizeSpeed(options.Speed);
            activeSourcePath = path;
            activeEncounter = encounter;
            var run = activeOptions = options with { Speed = playbackSpeed };
            status = new(LogReplayState.Playing, label, encounter.Snapshot.EnemyName,
                Math.Clamp(offset, 0, Math.Max(0, encounter.LineCount)), Math.Max(1, encounter.LineCount),
                TimeSpan.Zero, encounter.Snapshot.CombatDuration ?? TimeSpan.Zero, playbackSpeed, string.Empty);
            if (run.DispatchToExternalHosts) Interlocked.Increment(ref hostDispatchers);
            activeTask = Task.Run(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    ExecuteReplay(readLines(token), encounter, run, offset, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    lock (syncRoot)
                        if (!token.IsCancellationRequested)
                            status = status with { State = LogReplayState.Error, ErrorMessage = ex.Message };
                }
                finally
                {
                    lock (syncRoot)
                    {
                        if (overlayOwner == token)
                        {
                            overlayOwner = null;
                            EndOverlayDispatch(run);
                        }
                    }
                    if (run.DispatchToExternalHosts && Interlocked.Decrement(ref hostDispatchers) == 0)
                        onHostDispatchEnded?.Invoke();
                }
            });
        }
    }

    public void Pause()
    {
        lock (syncRoot)
        {
            if (status.State != LogReplayState.Playing)
            {
                return;
            }

            paused = true;
            Monitor.PulseAll(syncRoot);
            status = status with { State = LogReplayState.Paused };
        }
    }

    public void Resume()
    {
        lock (syncRoot)
        {
            if (status.State != LogReplayState.Paused)
            {
                return;
            }

            paused = false;
            status = status with { State = LogReplayState.Playing };
            Monitor.PulseAll(syncRoot);
        }
    }

    public void SetSpeed(double speed)
    {
        var normalized = NormalizeSpeed(speed);
        lock (syncRoot)
        {
            playbackSpeed = normalized;
            Monitor.PulseAll(syncRoot);
            activeOptions = activeOptions with { Speed = normalized };
            status = status with { Speed = normalized };
        }
    }

    public void SeekToFraction(double fraction)
    {
        string? path;
        ImportedLogEncounter? encounter;
        LogReplayOptions options;
        lock (syncRoot)
        {
            path = activeSourcePath;
            encounter = activeEncounter;
            options = activeOptions with { Speed = playbackSpeed };
        }

        if (string.IsNullOrWhiteSpace(path) || encounter is null)
        {
            return;
        }

        var clamped = Math.Clamp(fraction, 0.0, 0.99);
        var targetOffset = (int)Math.Round(clamped * Math.Max(0, encounter.LineCount - 1));
        Start(path, encounter, options, targetOffset);
    }

    public void Stop(bool clearMeterPreview = true)
    {
        lock (syncRoot)
        {
            CancelCurrentUnsafe();
            paused = false;
            if (status.State is LogReplayState.Playing or LogReplayState.Paused)
            {
                status = status with { State = LogReplayState.Stopped };
            }
            if (clearMeterPreview) onReplayCleared?.Invoke();
        }
    }

    public void NotifyLiveCombatStarted()
    {
        lock (syncRoot)
            if (IsRunning && activeOptions.StopOnLiveCombat) Stop(clearMeterPreview: true);
    }

    public Task WaitForCompletionAsync()
    {
        lock (syncRoot)
        {
            return activeTask;
        }
    }

    private void ExecuteReplay(
        IReadOnlyList<string> fightLines,
        ImportedLogEncounter encounter,
        LogReplayOptions options,
        int startOffsetLines,
        CancellationToken cancellationToken)
    {
        if (fightLines.Count == 0)
        {
            lock (syncRoot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                status = status with { State = LogReplayState.Completed, CurrentLineIndex = 0, TotalLines = 0 };
            }
            return;
        }

        // Seed OverlayPlugin / Hosts with zone, primary player, combatants, and party list first.
        var seedNow = DateTimeOffset.Now;
        if (options.DispatchToOverlays || options.DispatchToExternalHosts)
        {
            foreach (var header in encounter.ContextHeaderLines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dispatched = options.RebaseTimestamps
                    ? NetworkLogImporter.RebaseLogLineTimestamp(header, seedNow)
                    : header;
                dispatchLine(seedNow, dispatched, options.DispatchToOverlays, options.DispatchToExternalHosts);
            }
        }

        // Build progressive preview session from context headers + fight lines up to startOffsetLines.
        ProgressivePreviewSession? preview = options.UpdateLiveMeter && onLivePreviewUpdated is not null
            ? new ProgressivePreviewSession(encounter, resolveStatusName, isLimitBreakAction)
            : null;
        preview?.SeedHeaders(encounter.ContextHeaderLines);

        var clampedStart = Math.Clamp(startOffsetLines, 0, Math.Max(0, fightLines.Count - 1));
        var firstTimestamp = ExtractFirstTimestamp(fightLines) ?? encounter.Snapshot.StartTime;
        var totalDuration = encounter.Snapshot.CombatDuration ?? TimeSpan.Zero;
        DateTimeOffset? previousLineTime = null;
        double pendingMs = 0;
        var lastMeterEmit = DateTimeOffset.MinValue;

        for (var i = 0; i < fightLines.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawLine = fightLines[i];
            ParsedLogLine.TryHeader(rawLine, out _, out var lineTime);

            if (i < clampedStart)
            {
                preview?.ObserveLine(rawLine, i);
                continue;
            }

            if (previousLineTime is { } prev && lineTime > prev)
                pendingMs += Math.Min((lineTime - prev).TotalMilliseconds, MaximumSingleStepWait.TotalMilliseconds);
            pendingMs = WaitInterruptible(pendingMs, cancellationToken);
            if (lineTime != default && (previousLineTime is null || lineTime > previousLineTime))
                previousLineTime = lineTime;

            var now = DateTimeOffset.Now;
            var effectiveTime = options.RebaseTimestamps || lineTime == default ? now : lineTime;
            var dispatchedLine = options.RebaseTimestamps
                ? NetworkLogImporter.RebaseLogLineTimestamp(rawLine, effectiveTime)
                : rawLine;

            cancellationToken.ThrowIfCancellationRequested();
            if (options.DispatchToOverlays || options.DispatchToExternalHosts)
            {
                dispatchLine(effectiveTime, dispatchedLine, options.DispatchToOverlays, options.DispatchToExternalHosts);
            }

            cancellationToken.ThrowIfCancellationRequested();
            preview?.ObserveLine(rawLine, i);
            if (preview is not null && (now - lastMeterEmit >= MeterPreviewRefreshInterval || i == fightLines.Count - 1))
            {
                lastMeterEmit = now;
                var liveSnapshot = preview.BuildSnapshot(lineTime == default ? firstTimestamp : lineTime, isActive: i < fightLines.Count - 1);
                // Stop clears the meter preview; a snapshot built just before it must not pin
                // the replay back onto the meter afterwards.
                lock (syncRoot)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (liveSnapshot is not null) onLivePreviewUpdated?.Invoke(liveSnapshot);
                }
            }

            var elapsed = lineTime != default && lineTime >= firstTimestamp
                ? lineTime - firstTimestamp
                : TimeSpan.Zero;
            if (totalDuration > TimeSpan.Zero && elapsed > totalDuration)
            {
                elapsed = totalDuration;
            }

            lock (syncRoot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                status = status with
                {
                    State = paused ? LogReplayState.Paused : LogReplayState.Playing,
                    CurrentLineIndex = i + 1,
                    TotalLines = fightLines.Count,
                    Elapsed = elapsed,
                    TotalDuration = totalDuration > TimeSpan.Zero ? totalDuration : elapsed,
                    Speed = playbackSpeed,
                    LastLinePreview = TrimPreview(rawLine),
                };
            }
        }

        lock (syncRoot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            status = status with
            {
                State = LogReplayState.Completed,
                CurrentLineIndex = fightLines.Count,
                TotalLines = fightLines.Count,
                Elapsed = totalDuration > TimeSpan.Zero ? totalDuration : status.Elapsed,
            };
        }
    }

    private double WaitInterruptible(double remainingMs, CancellationToken cancellationToken)
    {
        lock (syncRoot)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (paused)
                {
                    Monitor.Wait(syncRoot);
                    continue;
                }

                var speed = playbackSpeed;
                if (speed == 0) return 0;
                // Carry fractional delays and timer overshoot across dense log lines.
                var delay = (int)(remainingMs / speed);
                if (delay < 1) return remainingMs;
                var started = Stopwatch.GetTimestamp();
                Monitor.Wait(syncRoot, delay);
                remainingMs -= Stopwatch.GetElapsedTime(started).TotalMilliseconds * speed;
            }
        }
    }

    private static List<string> ReadEncounterLines(
        string sourceLogPath,
        int startLine,
        int endLine,
        CancellationToken cancellationToken)
    {
        var lines = new List<string>(Math.Max(1, endLine - startLine + 1));
        using var reader = new NetworkLogReader(sourceLogPath);
        var current = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current >= startLine && current <= endLine)
            {
                lines.Add(line);
            }
            current++;
            if (current > endLine)
            {
                break;
            }
        }

        if (current <= endLine) throw new InvalidDataException("日志已变更，请重新导入。");
        return lines;
    }

    private static DateTimeOffset? ExtractFirstTimestamp(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (ParsedLogLine.TryHeader(line, out _, out var ts))
            {
                return ts;
            }
        }

        return null;
    }

    private static string TrimPreview(string line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return string.Empty;
        }

        return line.Length <= 110 ? line : line[..110] + "…";
    }

    private static double NormalizeSpeed(double speed)
    {
        if (double.IsNaN(speed) || speed <= 0)
        {
            return 0; // Instant mode
        }

        return Math.Clamp(speed, 0.25, 32.0);
    }

    private void CancelCurrentUnsafe()
    {
        if (activeCts is null)
        {
            return;
        }

        try
        {
            activeCts.Cancel();
            Monitor.PulseAll(syncRoot);
        }
        catch (ObjectDisposedException)
        {
        }

        activeCts.Dispose();
        activeCts = null;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Stop(clearMeterPreview: false);
    }

    private sealed class ProgressivePreviewSession
    {
        private readonly ImportedLogEncounter encounter;
        private readonly Func<uint, string?>? resolveStatusName;
        private readonly Func<uint, string, bool>? isLimitBreakAction;
        private readonly NetworkLogImporter.LogActors roster = new();
        private NetworkLogImporter.ActiveEncounterBuilder? builder;

        public ProgressivePreviewSession(ImportedLogEncounter encounter, Func<uint, string?>? resolveStatusName,
            Func<uint, string, bool>? isLimitBreakAction)
        {
            this.encounter = encounter;
            this.resolveStatusName = resolveStatusName;
            this.isLimitBreakAction = isLimitBreakAction;
        }

        public void SeedHeaders(IReadOnlyList<string> headers)
        {
            foreach (var header in headers)
            {
                if (!NetworkLogImporter.TryParseLogLineHeader(header, out var type, out _, out var fields))
                {
                    continue;
                }

                roster.Observe(type, fields);
            }

            builder = new NetworkLogImporter.ActiveEncounterBuilder(
                "replay",
                encounter.Index,
                encounter.Snapshot.TerritoryId,
                encounter.Snapshot.ZoneName,
                encounter.Snapshot.StartTime,
                encounter.StartLineNumber,
                encounter.ContextHeaderLines,
                roster,
                resolveStatusName, isLimitBreakAction, encounter.DamageShares, encounter.UseConfirmedDamage);
        }

        public void ObserveLine(string rawLine, int offset)
        {
            if (builder is null || !NetworkLogImporter.TryParseLogLineHeader(rawLine, out var type, out var ts, out var fields))
            {
                return;
            }

            if (type is "02" or "03" or "11")
            {
                var id = roster.Observe(type, fields);
                if (type != "03" || id != null && NetworkLogImporter.IsPlayerActorId(id))
                    builder.RefreshContext();
            }

            builder.ObserveFields(ts, fields, encounter.StartLineNumber + offset);
        }

        public ActEncounterSnapshot? BuildSnapshot(DateTimeOffset currentTime, bool isActive)
        {
            if (builder is not { HasMeaningfulCombat: true }) return null;
            // The imported damage clock can stop before the final healing lines.
            if (encounter.Snapshot.EndTime is { } end && (!isActive || currentTime > end))
                currentTime = end;
            return builder.BuildLivePreviewSnapshot(currentTime, isActive);
        }

    }
}
