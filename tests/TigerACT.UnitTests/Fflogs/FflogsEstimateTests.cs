using System.Net;
using System.Reflection;
using System.Text.Json;
using Dalamud.Plugin.Services;
using TigerACT.Core.Models;
using TigerACT.Fflogs;
using TigerACT.Infrastructure.Logging;
using TigerACT.Tests.Fixtures;

namespace TigerACT.UnitTests.Fflogs;

[Trait("Group", "stats")]
public sealed class FflogsEstimateTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("TigerACT-rankings-");
    private string CachePath => Path.Combine(root.FullName, "fflogs-estimates.json");
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose() => root.Delete(recursive: true);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 10)]
    [InlineData(100, 30)]
    [InlineData(150, 75)]
    [InlineData(300, 95)]
    public void InterpolationHandlesUnsortedSamplesAndTiedRanks(double amount, double expected)
    {
        FflogsCurvePoint[] points = [new(95, 200), new(30, 100), new(55, 100), new(10, 10)];
        Assert.Equal(expected, FflogsEstimateService.EstimatePercentile(points, amount));
    }

    [Fact]
    public async Task ExistingCacheKeepsRegionsSeparateAndFreezesFinishedScores()
    {
        var cn = new
        {
            EncounterId = 101, Difficulty = 101, EncounterName = "Vamp Fatale", SpecName = "warrior",
            FetchedAt = DateTimeOffset.UnixEpoch, Region = "CN", Partition = (int?)9, Metric = "dps",
            FormatVersion = 2, Points = new[] { new { Percentile = 50, Amount = 101 } },
        };
        var global = cn with
        {
            Region = "GLOBAL-LATEST", Partition = null, Points = [new { Percentile = 90, Amount = 101 }],
        };
        var curves = new[] { cn, global, cn with { FormatVersion = 1, SpecName = "Sage" },
            cn with { Metric = "rdps", SpecName = "Ninja" }, cn with { Partition = 8 }, global with { Partition = 9 } };
        await File.WriteAllTextAsync(CachePath, JsonSerializer.Serialize(new { Curves = curves }), TestToken);

        var chinese = true;
        await using var service = Open(new FflogsSettings { Enabled = true }, () => chinese,
            (_, _) => throw new InvalidOperationException("Offline cache only."));
        service.NotifyTerritoryChanged(1321, "Raid");
        var fight = LiveFight();
        Assert.Null(service.GetEstimate(fight with { CombatDuration = TimeSpan.FromSeconds(14) }));
        Assert.Equal(new FflogsReferenceSnapshot("CN", 9, "DPS", DateTimeOffset.UnixEpoch, 1), service.ReferenceSnapshot);
        var saved = service.CaptureAvailableEstimates(fight with { EndTime = fight.StartTime.AddSeconds(15) });
        chinese = false;
        Assert.Equal(new FflogsReferenceSnapshot("Global", null, "DPS", DateTimeOffset.UnixEpoch, 1), service.ReferenceSnapshot);
        Assert.Equal(90, service.GetEstimate(fight)!.Score);
        Assert.Equal(50, service.GetEstimate(saved)!.Score);
        Assert.True(service.GetEstimate(saved)!.IsStale);

        await service.SaveCacheAsync(TestToken);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(CachePath, TestToken));
        Assert.Equal(3, json.RootElement.GetProperty("Curves").GetArrayLength());
        Assert.Single(root.GetFiles());
        await using var reopened = Open(new FflogsSettings { Enabled = true }, () => chinese,
            (_, _) => throw new InvalidOperationException("Offline cache only."));
        reopened.NotifyTerritoryChanged(1321, "Raid");
        Assert.Equal(90, reopened.GetEstimate(fight)!.Score);
        chinese = true;
        Assert.Equal(50, reopened.GetEstimate(fight)!.Score);
    }

    [Fact]
    public async Task PartyUsesOneRegionAndPrefersMatchingIdsOverNames()
    {
        var reads = 0;
        await using var service = Open(new FflogsSettings { Enabled = true }, () => ++reads == 1,
            (_, _) => throw new InvalidOperationException("Offline cache only."));
        service.NotifyTerritoryChanged(1321, "Raid");
        var first = new Combatant("A", "Same", "war", true, 1515, 0, 0);
        var second = first with { Id = "B", IsLocalPlayer = false };
        var party = LiveFight() with { Combatants = [first, second] };

        Assert.Same(second, FflogsEstimateService.ResolveRankingCombatant(party, "b", "Same"));
        Assert.Same(first, FflogsEstimateService.ResolveRankingCombatant(party, "missing", "same"));
        Assert.Null(FflogsEstimateService.ResolveRankingCombatant(party, "", " "));
        Assert.Same(party, service.CaptureAvailableEstimates(party));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrankedJobDoesNotBlockParty(bool unmapped)
    {
        async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/oauth/token") return Json(new { access_token = "fixture" });
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var variables = body.RootElement.GetProperty("variables");
            if (variables.TryGetProperty("zoneId", out _))
            {
                var zone = new { name = "Raid", encounters = new[] { new { id = 101, name = "Vamp Fatale" } } };
                return Json(new { data = new { worldData = new { zone } } });
            }
            var available = variables.GetProperty("specName").GetString() == "Warrior";
            if (!available && unmapped) return Json(new { errors = new[] { new { message = "Unmapped class" } } });
            var rankings = Enumerable.Range(1, available ? 100 : 0).Reverse().Select(amount => new { amount });
            var encounter = new { name = "Vamp Fatale", characterRankings = new { rankings, hasMorePages = false } };
            return Json(new { data = new { worldData = new { encounter } } });
        }

        await using var service = Open(Enabled(), () => true, Respond);
        service.NotifyTerritoryChanged(1321, "Raid");
        await WaitUntilReady(service);
        var fight = LiveFight();
        service.RequestRefresh(fight with { Combatants = [new Combatant("2", "Other", "PLD", false, 100, 0, 0), ..fight.Combatants] });
        await WaitUntilIdle(service);
        Assert.Equal(1, service.ReferenceSnapshot.CurveCount);
        Assert.NotNull(service.GetEstimate(fight));
        Assert.NotEqual(FflogsEstimateState.RetryWaiting, service.Status.State);
        Assert.InRange(FflogsRankingCurve.Percentiles.Count, 18, 22);
    }
    [Theory]
    [InlineData(true, "CN", 9)]
    [InlineData(false, null, null)]
    public async Task SamplesPagedRankingsUsingTheSelectedRegion(bool chinese, string? server, int? partition)
    {
        var requests = new List<JsonElement>();
        var tokens = 0;
        async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/oauth/token")
            {
                tokens++;
                return Json(new { access_token = "fixture" });
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var variables = body.RootElement.GetProperty("variables");
            if (variables.TryGetProperty("zoneId", out _))
            {
                var zone = new { name = "Raid", encounters = new[] { new { id = 101, name = "Vamp Fatale" } } };
                return Json(new { data = new { worldData = new { zone } } });
            }

            requests.Add(variables.Clone());
            var page = variables.GetProperty("page").GetInt32();
            var rankings = Enumerable.Range(1, 201).Reverse().Skip((page - 1) * 100).Take(100).Select(amount => new { amount });
            var encounter = new { name = "Vamp Fatale", characterRankings = new { rankings, hasMorePages = page < 3 } };
            return Json(new { data = new { worldData = new { encounter } } });
        }

        await using var service = Open(Enabled(), () => chinese, Respond);
        Assert.Equal(0, service.ReferenceSnapshot.CurveCount);
        service.NotifyTerritoryChanged(1321, "Raid");
        await WaitUntilReady(service);
        var fight = LiveFight();
        service.RequestRefresh(fight);
        await WaitUntilReady(service);

        Assert.Equal(1, tokens);
        Assert.Equal(1, service.ReferenceSnapshot.CurveCount);
        Assert.Same(service.ReferenceSnapshot, service.ReferenceSnapshot);
        Assert.NotEmpty(requests);
        Assert.All(requests, request =>
        {
            Assert.Equal(server, request.GetProperty("serverRegion").GetString());
            Assert.Equal(partition, request.GetProperty("partition").Deserialize<int?>());
            Assert.Equal("Warrior", request.GetProperty("specName").GetString());
            Assert.Equal(101, request.GetProperty("difficulty").GetInt32());
        });
        Assert.Equal(50, service.GetEstimate(fight)!.Score);
    }

    [Fact]
    public async Task DisabledOrIncompleteCredentialsNeverStartRequests()
    {
        var settings = Enabled();
        settings.Enabled = false;
        var calls = 0;
        await using var service = Open(settings, () => true, (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });

        service.NotifyTerritoryChanged(1321, "Raid");
        service.RequestRefresh(null);
        Assert.Equal(FflogsEstimateState.Disabled, service.Status.State);
        settings.ClientSecret = "";
        settings.Enabled = true;
        service.NotifyCredentialsChanged();
        service.RequestRefresh(LiveFight());
        service.CaptureAvailableEstimates(LiveFight());
        Assert.Equal(FflogsEstimateState.NeedsCredentials, service.Status.State);
        Assert.False(service.IsRefreshing);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task DisablingCancelsTokenAndQueuedRankingsWithoutBackoff()
    {
        var settings = Enabled();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var service = Open(settings, () => true, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        service.NotifyTerritoryChanged(1321, "Raid");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        service.RequestRefresh(LiveFight());
        settings.Enabled = false;
        service.NotifyCredentialsChanged();
        await WaitUntilIdle(service);

        Assert.Equal(1, calls);
        Assert.False(service.IsAuthenticated);
        Assert.Equal(FflogsEstimateState.Disabled, service.Status.State);
        Assert.Null(service.Status.FailureKind);
        Assert.Null(service.Status.RetryAt);
        Assert.False(File.Exists(CachePath));
    }

    [Fact]
    public async Task ChangingCredentialsCancelsOldQueryAndVerifiesNewSessionOutsideRaid()
    {
        var settings = Enabled();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = 0;
        var bearers = new List<string>();
        await using var service = Open(settings, () => true, async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/oauth/token")
                return Json(new { access_token = $"session-{++tokens}" });

            bearers.Add(request.Headers.Authorization!.Parameter!);
            if (bearers.Count == 1)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            var zone = new { name = "Raid", encounters = new[] { new { id = 101, name = "Vamp Fatale" } } };
            return Json(new { data = new { worldData = new { zone } } });
        });
        service.NotifyTerritoryChanged(0, "Outside");
        service.RequestRefresh(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.True(service.IsAuthenticated);
        settings.ClientSecret = "replacement";
        service.NotifyCredentialsChanged();
        Assert.False(service.IsAuthenticated);
        service.RequestRefresh(null);
        await WaitUntilIdle(service);

        Assert.Equal(["session-1", "session-2"], bearers);
        Assert.True(service.IsAuthenticated);
        Assert.Equal(FflogsEstimateState.InactiveContent, service.Status.State);
        Assert.Null(service.Status.FailureKind);
        Assert.Null(service.Status.RetryAt);
        Assert.True(File.Exists(CachePath));
    }

    [Fact]
    public async Task ShutdownCancelsTheInFlightRequestAndDrainsTheWorker()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = false;
        await using var service = Open(Enabled(), () => true, async (_, token) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { ended = true; }
            throw new InvalidOperationException();
        });
        service.NotifyTerritoryChanged(1321, "Raid");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        service.BeginShutdown();
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.True(ended);
        Assert.Null(service.Status.FailureKind);
    }

    private static Encounter LiveFight() => HistoryFixture.Fight(0, 1321) with
    {
        EndTime = null, CombatDuration = TimeSpan.FromSeconds(15),
        Combatants = [new Combatant("1", "Self", "WAR", true, 1515, 0, 0)],
    };

    private static FflogsSettings Enabled() => new() { Enabled = true, ClientId = "fixture", ClientSecret = "test" };

    private FflogsEstimateService Open(FflogsSettings settings, Func<bool> chinese,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        => new(() => settings, CachePath, new PluginLogger(DispatchProxy.Create<IPluginLog, SilentLog>()),
            new HttpClient(new Transport(respond)), TimeProvider.System, chinese);

    private static HttpResponseMessage Json(object value)
        => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };

    private static async Task WaitUntilIdle(FflogsEstimateService service)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (service.IsRefreshing)
            await Task.Delay(10, timeout.Token);
    }

    private static async Task WaitUntilReady(FflogsEstimateService service)
    {
        await WaitUntilIdle(service);
        Assert.Equal(FflogsEstimateState.Ready, service.Status.State);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => respond(request, token);
    }

    public class SilentLog : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    [Fact]
    public async Task DynamicUltimateUsesLatestPartitionAndIsolatesMetrics()
    {
        var settings = Enabled();
        settings.RankingMetric = "rdps";
        var requests = new List<(string?, int)>();
        async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/oauth/token") return Json(new { access_token = "fixture" });
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var variables = body.RootElement.GetProperty("variables");
            if (variables.TryGetProperty("zoneId", out _))
            {
                Assert.Contains("zones", body.RootElement.GetProperty("query").GetString());
                var zone = new
                {
                    name = "Ultimate", partitions = new[] { new { id = 12 }, new { id = 8 } },
                    difficulties = new[] { new { id = 101 } },
                    encounters = new[] { new { id = 7777, name = "The Omega Protocol (Ultimate)" } },
                };
                return Json(new { data = new { worldData = new { zones = new[] { zone } } } });
            }
            requests.Add((variables.GetProperty("metric").GetString(), variables.GetProperty("partition").GetInt32()));
            var rankings = Enumerable.Range(1, 100).Reverse().Select(amount => new { amount });
            var encounter = new { name = "The Omega Protocol", characterRankings = new { rankings, hasMorePages = false } };
            return Json(new { data = new { worldData = new { encounter } } });
        }

        await using var service = Open(settings, () => false, Respond);
        service.NotifyTerritoryChanged(1122, "绝欧米茄验证战");
        await WaitUntilReady(service);
        Assert.Equal(7777, service.ActiveEncounter!.EncounterId);
        var fight = LiveFight() with { TerritoryId = 1122, Combatants = [LiveFight().Combatants[0] with { Rdps = 40 }] };
        service.RequestRefresh(fight);
        await WaitUntilReady(service);
        Assert.Equal("rDPS", service.GetEstimate(fight)!.Metric);
        Assert.All(requests, pair => Assert.Equal(("rdps", 12), pair));
        settings.RankingMetric = "dps";
        Assert.Equal(0, service.ReferenceSnapshot.CurveCount);
        service.RequestRefresh(fight);
        await WaitUntilReady(service);
        Assert.Equal("DPS", service.GetEstimate(fight)!.Metric);
        Assert.Contains(("dps", 12), requests);
        await service.SaveCacheAsync(TestToken);
        var offline = new FflogsSettings { Enabled = true, RankingMetric = "rdps" };
        await using var reopened = Open(offline, () => false, (_, _) => throw new InvalidOperationException());
        reopened.NotifyTerritoryChanged(1122, "绝欧米茄验证战");
        Assert.Equal("rDPS", reopened.GetEstimate(fight)!.Metric);
        offline.RankingMetric = "dps";
        Assert.Equal("DPS", reopened.GetEstimate(fight)!.Metric);
    }
}
