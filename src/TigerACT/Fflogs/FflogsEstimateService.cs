using System.Numerics;
using TigerACT.Core.Models;
using TigerACT.Infrastructure.Logging;

namespace TigerACT.Fflogs;

public enum FflogsEstimateState
{
    Disabled,
    NeedsCredentials,
    Idle,
    Loading,
    Ready,
    InactiveContent,
    Error,
    RequestsPaused,
    RetryWaiting,
}

public sealed record FflogsEstimateStatus(FflogsEstimateState State, string Message)
{
    public FflogsFailureKind? FailureKind { get; init; }
    public DateTimeOffset? RetryAt { get; init; }
}

public sealed record FflogsActiveEncounter(
    uint TerritoryId,
    int Phase,
    int EncounterId,
    string EncounterName,
    int Difficulty);

public sealed record FflogsEstimate(
    double Percentile,
    Vector4 Color,
    string EncounterName,
    DateTimeOffset DataUpdatedAt,
    string Metric,
    bool IsStale)
{
    public int Score => Math.Clamp((int)Math.Round(Percentile), 0, 100);
}

public sealed record FflogsReferenceSnapshot(
    string Region,
    int? Partition,
    string Metric,
    DateTimeOffset? LatestDataUpdatedAt,
    int CurveCount);

public sealed class FflogsEstimateService : IAsyncDisposable
{
    internal const int CurrentCurveFormatVersion = 2;

    private readonly Func<FflogsSettings> configuration;
    private readonly Func<bool> isChina;
    private readonly PluginLogger log;
    private readonly FflogsEstimateCache cache;
    private readonly FflogsRequestGuard guard;
    private readonly FflogsRankingClient client;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Lock workLock = new();
    private readonly TimeProvider clock;
    private readonly Dictionary<WorkKey, DateTimeOffset> unavailableJobs = [];
    private readonly Dictionary<WorkKey, (Task Work, CancellationTokenSource Stop)> workers = [];
    private Task? cancellation;
    private Task? disposal;
    private volatile FflogsEstimateStatus status = new(FflogsEstimateState.Disabled, "FFLogs estimation is disabled.");
    private volatile Location location = new(0, "", null);
    private readonly Lock locationLock = new();

    private sealed record Location(uint Territory, string Zone, FflogsActiveEncounter? Current);
    private readonly record struct WorkKey(long Epoch, RankingTarget? Target);
    private readonly record struct RankingContext(FflogsActiveEncounter Fight, FflogsRankingScope Scope)
    {
        internal RankingTarget ForJob(string job) => new(Scope, Fight.EncounterId, Fight.Difficulty, job);
    }

    public FflogsEstimateService(
        Func<FflogsSettings> getSettings,
        string cachePath,
        PluginLogger logger,
        Func<bool>? useChineseRankings = null)
        : this(getSettings, cachePath, logger,
            new HttpClient { Timeout = TimeSpan.FromSeconds(20) }, TimeProvider.System, useChineseRankings)
    {
    }

    internal FflogsEstimateService(
        Func<FflogsSettings> getSettings,
        string cachePath,
        PluginLogger logger,
        HttpClient httpClient,
        TimeProvider timeProvider,
        Func<bool>? useChineseRankings = null)
    {
        configuration = getSettings;
        isChina = useChineseRankings ?? (static () => true);
        log = logger;
        clock = timeProvider;
        guard = new(timeProvider);
        cache = new(cachePath, logger);
        client = new(httpClient, timeProvider, Settings, guard, Fail);
        TryAuthorize(Settings(), out _);
    }

    private FflogsSettings Settings() => configuration().Snapshot();
    private FflogsRankingScope Scope => ScopeFor(ActiveEncounter);
    private FflogsRankingScope ScopeFor(FflogsActiveEncounter? fight)
    {
        var scope = CurrentFflogsEncounterTable.GetRankingScope(isChina());
        var row = fight == null ? null : cache.Catalog.FirstOrDefault(e => e.Id == fight.EncounterId);
        return scope with
        {
            Partition = row?.Partition ?? (fight != null && !CurrentFflogsEncounterTable.IsSupportedEncounter(fight.EncounterId)
                ? null : scope.Partition),
            Metric = configuration().RankingMetric == "rdps" ? "rdps" : "dps",
        };
    }
    private RankingContext? CurrentRanking => ActiveEncounter is { } fight ? new(fight, ScopeFor(fight)) : null;
    public FflogsReferenceSnapshot ReferenceSnapshot => cache.Describe(Scope);
    public FflogsActiveEncounter? ActiveEncounter => location.Current;
    internal bool IsAuthenticated => client.IsAuthenticated(configuration());
    internal bool IsRefreshing
    {
        get { lock (workLock) return workers.Count != 0; }
    }

    public FflogsEstimateStatus Status
    {
        get
        {
            var current = configuration();
            guard.Synchronize(current);
            return Configured(current) ? guard.Failure ?? status : status;
        }
    }

    public FflogsEstimate? GetEstimate(Encounter encounter)
    {
        var fight = encounter.FflogsRankingEncounter ?? encounter;
        return Lookup(fight, fight.Combatants.FirstOrDefault(c => c.IsLocalPlayer));
    }

    public FflogsEstimate? GetEstimate(Encounter encounter, string combatantId, string combatantName)
    {
        var fight = encounter.FflogsRankingEncounter ?? encounter;
        return Lookup(fight, ResolveRankingCombatant(fight, combatantId, combatantName));
    }

    private FflogsEstimate? Lookup(Encounter fight, Combatant? player)
    {
        if (player is null) return null;
        if (!fight.IsActive) return GetPersistedEstimate(player);

        var settings = Settings();
        var seconds = fight.EffectiveDuration.TotalSeconds;
        if (!settings.Enabled || seconds < 15 || string.IsNullOrWhiteSpace(player.Job)) return null;

        var job = Spec(player.Job);
        var context = ResolveContext(fight);
        var estimate = FromCache(context, player, seconds, job, settings.CacheHours);
        if (estimate is not null) SetReady(estimate.EncounterName, job);
        if ((estimate is null || (estimate.IsStale && Configured(settings))) && TryAuthorize(settings, out var epoch))
            ScheduleJobs(epoch, context, [job]);
        return estimate;
    }

    private RankingContext? ResolveContext(Encounter fight)
    {
        if (ActiveEncounter is null && fight.TerritoryId is > 0)
        {
            lock (locationLock)
                if (location.Current is null && location.Territory == fight.TerritoryId)
                    location = location with { Current = Match(location.Territory, 1, location.Zone, fight.EnemyName) };
        }
        return CurrentRanking;
    }

    private FflogsEstimate? FromCache(RankingContext? context, Combatant player, double seconds, string job, int hours)
    {
        if (context is not { } ranking || job.Length == 0) return null;
        if (ranking.Scope.Metric == "rdps") return player.Rdps > 0 ? cache.Find(ranking.ForJob(job), player.Rdps, hours) : null;
        var dps = player.Dps > 0 ? player.Dps : player.TotalDamage / seconds;
        return cache.Find(ranking.ForJob(job), dps, hours);
    }

    public Encounter CaptureAvailableEstimates(Encounter encounter)
    {
        var settings = Settings();
        if (!settings.Enabled) return encounter;
        var ranking = encounter.FflogsRankingEncounter ?? encounter;
        var duration = ranking.EffectiveDuration.TotalSeconds;
        if (duration < 15) return encounter;

        var context = ResolveContext(ranking);
        var canRefresh = ranking.IsActive && Configured(settings);
        Combatant[]? updated = null;
        HashSet<string>? pending = null;
        for (var i = 0; i < encounter.Combatants.Count; i++)
        {
            var row = encounter.Combatants[i];
            var source = ResolveRankingCombatant(ranking, row.Id, row.Name);
            if (source is null) continue;

            var job = Spec(source.Job);
            var result = GetPersistedEstimate(source);
            if (ranking.IsActive && result != null && !string.Equals(result.Metric, settings.RankingMetric, StringComparison.OrdinalIgnoreCase))
            {
                updated ??= encounter.Combatants.ToArray();
                updated[i] = row with { FflogsPercentile = null, FflogsMetric = null, FflogsEncounterName = null,
                    FflogsDataUpdatedAt = null, FflogsDataStale = false };
                result = null;
            }
            result ??= FromCache(context, source, duration, job, settings.CacheHours);
            if (canRefresh && job.Length > 0 && result?.IsStale != false)
            {
                pending ??= new(StringComparer.OrdinalIgnoreCase);
                pending.Add(job);
            }

            if (result is null) continue;
            updated ??= encounter.Combatants.ToArray();
            updated[i] = row with
            {
                FflogsEncounterName = result.EncounterName,
                FflogsMetric = result.Metric,
                FflogsPercentile = result.Percentile,
                FflogsDataStale = result.IsStale,
                FflogsDataUpdatedAt = result.DataUpdatedAt,
            };
        }

        if (pending is not null && TryAuthorize(settings, out var epoch))
            ScheduleJobs(epoch, context, pending);

        return updated is null ? encounter : encounter with { Combatants = updated };
    }

    internal static bool HasPersistedEstimate(Combatant? member)
        => member?.FflogsPercentile is >= 0 and <= 100 &&
           member.FflogsDataUpdatedAt is { } at && at != default &&
           !string.IsNullOrWhiteSpace(member.FflogsEncounterName) &&
           (string.Equals(member.FflogsMetric, "dps", StringComparison.OrdinalIgnoreCase) ||
         member.FflogsMetric == "rDPS");

    internal static FflogsEstimate? GetPersistedEstimate(Combatant combatant)
    {
        if (!HasPersistedEstimate(combatant)) return null;
        var score = combatant.FflogsPercentile!.Value;
        return new(score, ColorForPercentile(score), combatant.FflogsEncounterName!, combatant.FflogsDataUpdatedAt!.Value,
            combatant.FflogsMetric!, combatant.FflogsDataStale);
    }

    internal static Combatant? ResolveRankingCombatant(Encounter encounter, string combatantId, string combatantName)
    {
        var players = encounter.Combatants;
        if (!string.IsNullOrWhiteSpace(combatantId))
        {
            for (var i = 0; i < players.Count; i++)
                if (StringComparer.OrdinalIgnoreCase.Equals(players[i].Id, combatantId)) return players[i];
        }
        if (!string.IsNullOrWhiteSpace(combatantName))
        {
            foreach (var row in players)
                if (StringComparer.OrdinalIgnoreCase.Equals(row.Name, combatantName)) return row;
        }
        return null;
    }

    internal static IReadOnlyList<string> ResolveFflogsSpecs(Encounter encounter)
        => encounter.Combatants.Select(row => Spec(row.Job)).Where(job => job.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static Vector4 ColorForPercentile(double percentile) => FflogsRankingCurve.Color(percentile);

    internal static double EstimatePercentile(IReadOnlyList<FflogsCurvePoint> points, double amount)
        => new FflogsRankingCurve(points).Evaluate(amount);

    internal Task SaveCacheAsync(CancellationToken cancellationToken) => cache.SaveAsync(cancellationToken);

    internal static string CreateCacheTemporaryPath(string destinationPath) => $"{destinationPath}.{Guid.NewGuid():N}.tmp";

    public void RequestRefresh(Encounter? encounter)
    {
        lock (workLock) unavailableJobs.Clear();
        guard.RequestManualRetry();
        if (!TryAuthorize(Settings(), out var epoch)) return;
        var jobs = encounter is null ? [] : ResolveFflogsSpecs(encounter.FflogsRankingEncounter ?? encounter);
        if (jobs.Count == 0) Schedule(epoch, null, force: true);
        else ScheduleJobs(epoch, CurrentRanking, jobs);
    }

    public void NotifyCredentialsChanged()
    {
        var settings = Settings();
        var epoch = guard.Synchronize(settings);
        client.ForgetToken();
        lock (workLock)
        {
            foreach (var (key, worker) in workers)
                if (key.Epoch != epoch) _ = worker.Stop.CancelAsync();
        }
        if (!TryAuthorize(settings, out _)) return;
        status = ActiveEncounter is null ? Inactive() : CredentialsReady();
    }

    public void NotifyTerritoryChanged(uint territoryId, string zoneName)
    {
        var active = Match(territoryId, 1, zoneName);
        lock (locationLock) location = new(territoryId, zoneName?.Trim() ?? "", active);
        var settings = Settings();
        if (active is null && Configured(settings))
        {
            status = Inactive();
            if (territoryId > 0 && cache.NeedsCatalog && TryAuthorize(settings, out var discovery))
                Schedule(discovery, null, false);
            return;
        }
        if (!TryAuthorize(settings, out var epoch) || active is null) return;
        status = Matched(active, FflogsEstimateState.Idle);
        Schedule(epoch, null, force: false);
    }

    internal void ObserveAction(uint actionId)
    {
        FflogsActiveEncounter? next;
        lock (locationLock)
        {
            var previous = location;
            if (previous.Current is not { } active) return;
            var phase = CurrentFflogsEncounterTable.ObservePhase(previous.Territory, active.Phase, actionId);
            if (phase == active.Phase) return;
            next = Match(previous.Territory, phase);
            location = previous with { Current = next };
        }
        if (next is not null && TryAuthorize(Settings(), out _))
            status = new(FflogsEstimateState.Idle,
                $"Automatically switched to {next.EncounterName} (FFLogs encounter {next.EncounterId}).");
    }

    private FflogsActiveEncounter? Match(uint territory, int phase, string? zone = null, string? enemy = null)
    {
        if (!CurrentFflogsEncounterTable.TryResolve(territory, phase, out var match))
        {
            var row = CurrentFflogsEncounterTable.ResolveCatalog(cache.Catalog, territory, zone ?? "", enemy);
            return row == null ? null : new(territory, phase, row.Id, row.Name, row.Difficulty);
        }
        return new(match.TerritoryId, match.Phase, match.EncounterId, match.EncounterName, match.Difficulty);
    }

    private static bool Configured(FflogsSettings options)
        => options.Enabled && !string.IsNullOrWhiteSpace(options.ClientId) && !string.IsNullOrWhiteSpace(options.ClientSecret);

    private bool TryAuthorize(FflogsSettings options, out long epoch)
    {
        epoch = guard.Synchronize(options);
        if (!Configured(options))
        {
            status = options.Enabled
                ? new(FflogsEstimateState.NeedsCredentials, "FFLogs API credentials are required.")
                : new(FflogsEstimateState.Disabled, "FFLogs estimation is disabled.");
            return false;
        }

        if ((guard.Failure ?? status).State is FflogsEstimateState.NeedsCredentials or FflogsEstimateState.Disabled)
            status = CredentialsReady();
        return guard.CanRequest(epoch);
    }

    private static FflogsEstimateStatus CredentialsReady()
        => new(FflogsEstimateState.Idle, "FFLogs credentials are ready to be tested.");

    private static FflogsEstimateStatus Matched(FflogsActiveEncounter fight, FflogsEstimateState state)
        => new(state, $"Automatically matched {fight.EncounterName} (FFLogs encounter {fight.EncounterId}).");

    private void SetReady(string encounter, string job)
        => status = new(FflogsEstimateState.Ready, $"FFLogs estimate ready: {encounter} / {job}.");

    private FflogsEstimateStatus Inactive()
    {
        var place = location;
        var name = place.Zone.Length > 0 ? place.Zone : $"territory {place.Territory}";
        return new(FflogsEstimateState.InactiveContent, $"{name} is not part of the current FFLogs ranking tier.");
    }

    private void ScheduleJobs(long epoch, RankingContext? context, IEnumerable<string> jobs)
    {
        if (context is not { } ranking)
        {
            status = Inactive();
            return;
        }
        foreach (var job in jobs) Schedule(epoch, ranking.ForJob(job), force: false);
    }

    private void Schedule(long epoch, RankingTarget? target, bool force)
    {
        var key = new WorkKey(epoch, target);
        lock (workLock)
        {
            if (!force && unavailableJobs.GetValueOrDefault(key) > clock.GetUtcNow()) return;
            if (cancellation is not null || workers.ContainsKey(key) || !guard.CanRequest(epoch)) return;
            status = new(FflogsEstimateState.Loading, target is null
                ? "Refreshing FFLogs encounter catalog…"
                : "Loading FFLogs public ranking samples…");
            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            workers.Add(key, (Task.Run(() => RefreshAsync(key, force, stop.Token)), stop));
        }
    }

    private async Task RefreshAsync(WorkKey key, bool force, CancellationToken token)
    {
        try
        {
            var epoch = key.Epoch;
            guard.Check(epoch);
            var fetch = force || cache.NeedsCatalog;
            if (fetch)
            {
                var catalog = await client.CatalogAsync(epoch, token).ConfigureAwait(false);
                CheckCurrent(epoch);
                cache.ReplaceCatalog(catalog, DateTimeOffset.UtcNow);
                lock (locationLock)
                    location = location with { Current = Match(location.Territory, location.Current?.Phase ?? 1, location.Zone) };
                await cache.SaveAsync(token).ConfigureAwait(false);
            }

            if (key.Target is not { } query)
            {
                if (fetch) Succeeded(epoch);
                status = ActiveEncounter is { } fight ? Matched(fight, FflogsEstimateState.Ready) : Inactive();
                return;
            }

            if (!cache.ContainsEncounter(query.EncounterId) ||
                !cache.Supports(query.EncounterId, query.Difficulty))
                throw new InvalidDataException("Unranked encounter.");

            if (cache.Catalog.FirstOrDefault(e => e.Id == query.EncounterId)?.Partition is int latest)
                query = query with { Scope = query.Scope with { Partition = latest } };
            var curve = await FflogsRankingCurve.SampleAsync(query,
                page => client.PageAsync(query, page, epoch, token)).ConfigureAwait(false);
            CheckCurrent(epoch);
            cache.Store(query, curve);
            await cache.SaveAsync(token).ConfigureAwait(false);
            Succeeded(epoch);

            var current = ActiveEncounter;
            if (current is null) status = Inactive();
            else if (query.Scope == Scope && current.EncounterId == query.EncounterId && current.Difficulty == query.Difficulty)
                SetReady(curve.EncounterName, query.SpecName);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (FflogsRequestSuppressedException) { }
        catch (Exception ex) when (key.Target != null && (ex is FflogsRankingClient.UnrankedJobException ||
            ex is InvalidDataException && FflogsRankingClient.IsJobError(ex.Message)))
        {
            lock (workLock)
            {
                unavailableJobs[key] = clock.GetUtcNow().AddMinutes(15);
                if (workers.Count == 1 && status.State == FflogsEstimateState.Loading)
                    status = ActiveEncounter is { } fight ? Matched(fight, FflogsEstimateState.Idle) : Inactive();
            }
        }
        catch (Exception e)
        {
            var stage = key.Target is null ? "encounter catalog" : "ranking data";
            Fail(key.Epoch, FflogsRequestException.FromException(e, stage));
        }
        finally
        {
            lock (workLock)
                if (workers.Remove(key, out var worker)) worker.Stop.Dispose();
        }
    }

    private void CheckCurrent(long epoch)
    {
        guard.Synchronize(Settings());
        guard.Check(epoch);
    }

    private void Fail(long epoch, FflogsRequestException error)
    {
        guard.Synchronize(Settings());
        if (!guard.RecordFailure(epoch, error)) return;
        var failure = guard.Failure;
        var detail = failure?.State == FflogsEstimateState.RequestsPaused
            ? "paused; update credentials or use Test and refresh."
            : $"backing off until {failure?.RetryAt:O}.";
        log.Warning($"{error.Message} Automatic FFLogs requests are {detail}");
    }

    private void Succeeded(long epoch)
    {
        CheckCurrent(epoch);
        if (guard.RecordSuccess(epoch))
            log.Information("FFLogs requests recovered; ranking data refreshed successfully.");
    }

    public void BeginShutdown()
    {
        lock (workLock) cancellation ??= lifetime.CancelAsync();
    }

    public ValueTask DisposeAsync()
    {
        lock (workLock)
        {
            cancellation ??= lifetime.CancelAsync();
            disposal ??= StopAsync(Task.WhenAll(workers.Values.Select(worker => worker.Work).Append(cancellation)));
            return new(disposal);
        }
    }

    private async Task StopAsync(Task drain)
    {
        try
        {
            await drain.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception e)
        {
            log.Error(e, "FFLogs background shutdown failed.");
        }
        finally
        {
            client.Dispose();
            cache.Dispose();
            lifetime.Dispose();
        }
    }

    private static string Spec(string? job)
    {
        var code = job?.Trim() ?? "";
        return Jobs.TryGetValue(code, out var name) ? name : code.ToUpperInvariant();
    }

    private static readonly Dictionary<string, string> Jobs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AST"] = "Astrologian",
        ["BLM"] = "BlackMage",
        ["BLU"] = "BlueMage",
        ["BRD"] = "Bard",
        ["DNC"] = "Dancer",
        ["DRG"] = "Dragoon",
        ["DRK"] = "DarkKnight",
        ["GNB"] = "Gunbreaker",
        ["MCH"] = "Machinist",
        ["MNK"] = "Monk",
        ["NIN"] = "Ninja",
        ["PCT"] = "Pictomancer",
        ["PLD"] = "Paladin",
        ["RDM"] = "RedMage",
        ["RPR"] = "Reaper",
        ["SAM"] = "Samurai",
        ["SCH"] = "Scholar",
        ["SGE"] = "Sage",
        ["SMN"] = "Summoner",
        ["VPR"] = "Viper",
        ["WAR"] = "Warrior",
        ["WHM"] = "WhiteMage",
    };
}

public sealed record FflogsCurvePoint(double Percentile, double Amount);

public sealed record FflogsCurveCacheEntry(
    int EncounterId,
    string EncounterName,
    string SpecName,
    DateTimeOffset FetchedAt,
    IReadOnlyList<FflogsCurvePoint> Points,
    int Difficulty = 0,
    string Region = "",
    int? Partition = 0,
    string Metric = "",
    int FormatVersion = 0);

public sealed record FflogsEncounterCatalogEntry(int Id, string Name, string ZoneName, bool Frozen,
    int? Partition = null, int Difficulty = 0);

public sealed record FflogsCacheDocument(
    DateTimeOffset CatalogFetchedAt,
    IReadOnlyList<FflogsEncounterCatalogEntry> Encounters,
    IReadOnlyList<FflogsCurveCacheEntry> Curves);

internal sealed record FflogsRankingPage(string EncounterName, bool HasMorePages, IReadOnlyList<double> Amounts);
