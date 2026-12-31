using System.IO.Pipes;
using System.Text.Json;
using TigerACT.Core.Models;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Protocol;

[Trait("Group", "runtime")]
public sealed class McpLiveTests
{
    private static readonly Encounter Fight = new(
        Guid.NewGuid(), DateTimeOffset.UnixEpoch, null, "Test Zone", "Pet (Example Player)",
        [new("private-id", "Example Player", "PLD", true, 400, 100, 1, 40)],
        [new(DateTimeOffset.UnixEpoch, "private-id", "Example Player", "Private Enemy")], [])
    {
        CombatDuration = TimeSpan.FromSeconds(10),
    };

    [Fact]
    public async Task ParallelQueriesSurviveReloadCollisionDisconnectCallbackFailureAndOversize()
    {
        var token = TestContext.Current.CancellationToken;
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        var profile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var name = McpLiveProtocol.PipeName(profile);
        using var old = new NamedPipeServerStream(name, PipeDirection.InOut, 1);
        var calls = 0;
        var server = McpLiveServer.RunAsync(profile, () => Interlocked.Increment(ref calls) switch
        {
            1 => throw new InvalidOperationException(),
            2 => new() { ["value"] = new string('x', McpLiveProtocol.MaximumResponseBytes) },
            _ => new() { ["ready"] = true },
        }, anonymous => McpLiveServer.Current(true, Fight, anonymous), shutdown.Token);
        try
        {
            await Task.Delay(100, token);
            old.Dispose();
            using (var dropped = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
                await dropped.ConnectAsync(1500, token);
            Assert.Null(await McpLiveProtocol.QueryAsync(profile, "get_status", cancellationToken: token));
            var large = await McpLiveProtocol.QueryAsync(profile, "get_status", cancellationToken: token);
            Assert.True(large?.GetProperty("truncated").GetBoolean());
            using var stalled = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stalled.ConnectAsync(1500, token);
            for (var i = 0; i < 8; i++)
            {
                var replies = await Task.WhenAll(
                    McpLiveProtocol.QueryAsync(profile, "get_status", cancellationToken: token),
                    McpLiveProtocol.QueryAsync(profile, "get_current_encounter", cancellationToken: token));
                Assert.True(replies[0]?.GetProperty("ready").GetBoolean());
                Assert.Equal(100, replies[1]?.GetProperty("combatants")[0].GetProperty("effective_healing").GetInt32());
            }
        }
        finally
        {
            await shutdown.CancelAsync();
            try { await server.WaitAsync(TimeSpan.FromSeconds(3), token); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task ShutdownWhileWaitingReleasesPipeForImmediateReload()
    {
        var profile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        for (var i = 0; i < 4; i++)
        {
            using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var server = McpLiveServer.RunAsync(profile, () => new(), _ => new(), shutdown.Token);
            await shutdown.CancelAsync();
            try { await server.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            Assert.True(server.IsCompleted);
        }
    }
    [Fact]
    public async Task PipeOnlyServesLiveQueriesAndClosesOnShutdown()
    {
        var token = TestContext.Current.CancellationToken;
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        var profile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var calls = 0;
        var server = McpLiveServer.RunAsync(profile,
            () => new() { ["ready"] = true, ["calls"] = Interlocked.Increment(ref calls) },
            anonymous => McpLiveServer.Current(true, Fight, anonymous), shutdown.Token);
        NamedPipeClientStream Client() => new(".", McpLiveProtocol.PipeName(profile), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var stalled = Client();
        try
        {
            using (var unknown = Client())
            {
                await unknown.ConnectAsync(1000, token);
                await unknown.WriteAsync(new byte[] { 255 }, token);
                Assert.Equal(0, await unknown.ReadAsync(new byte[1], token));
            }

            var status = await McpLiveProtocol.QueryAsync(profile + Path.DirectorySeparatorChar,
                "get_status", cancellationToken: token);
            Assert.Equal(1, status?.GetProperty("calls").GetInt32());
            var anonymous = await McpLiveProtocol.QueryAsync(profile, "get_current_encounter", cancellationToken: token);
            Assert.NotNull(anonymous);
            var json = anonymous.Value.GetRawText();
            Assert.DoesNotContain("Example Player", json);
            Assert.DoesNotContain("private-id", json);
            Assert.DoesNotContain("Private Enemy", json);
            Assert.Contains(McpLiveProtocol.Alias("Example Player"), json);
            Assert.Equal(400, anonymous.Value.GetProperty("encounter").GetProperty("total_damage").GetInt64());

            var named = await McpLiveProtocol.QueryAsync(profile, "get_current_encounter", false, token);
            Assert.Equal("Example Player", named?.GetProperty("combatants")[0].GetProperty("player").GetString());
            await Assert.ThrowsAsync<ArgumentException>(() =>
                McpLiveProtocol.QueryAsync(profile, "reset", cancellationToken: token));
            await stalled.ConnectAsync(1000, token);
        }
        finally
        {
            await shutdown.CancelAsync();
            try { await server.WaitAsync(TimeSpan.FromSeconds(3), token); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
        Assert.True(server.IsCompleted);
        Assert.Null(await McpLiveProtocol.QueryAsync(profile, "get_status", cancellationToken: token));
    }

    [Fact]
    public void LiveMetricsPreserveBossLabelsAndHidePlayersAndPetOwners()
    {
        var player = Fight.Combatants[0] with
        {
            Adps = 35, Ndps = 30, EHps = 7, ActiveUptimePercent = 80, HighestDamageAction = "Strike",
            RaidBuffGivenDamage = 15, FflogsMetric = "rdps", CriticalDirectHits = 2,
        };
        var boss = player with { Id = "40000001", Name = "Boss", IsLocalPlayer = false };
        var fight = Fight with { Combatants = [player, boss, boss with { Id = "40000002", Name = "Pet (Example Player)" }] };
        var result = McpLiveServer.Current(true, fight, true);
        Assert.DoesNotContain("Example Player", result.ToJsonString());
        var rows = result["combatants"]!;
        Assert.Equal("Boss", rows[1]!["player"]!.GetValue<string>());
        Assert.Equal(35, rows[0]!["adps"]!.GetValue<double>());
        Assert.Equal(7, rows[0]!["effective_hps"]!.GetValue<double>());
        Assert.Equal(2, rows[0]!["critical_direct_hits"]!.GetValue<int>());
        Assert.Equal("Strike", rows[0]!["highest_damage_action"]!.GetValue<string>());
    }

    [Fact]
    public void StoppedParserCompletedPullsAndImportsAreNotLive()
    {
        foreach (var (running, fight) in new[]
        {
            (false, Fight),
            (true, Fight with { EndTime = Fight.StartTime.AddSeconds(10) }),
            (true, Fight with { IsImported = true }),
        })
        {
            var result = JsonSerializer.SerializeToElement(McpLiveServer.Current(running, fight, true));
            Assert.False(result.GetProperty("active").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("encounter").ValueKind);
            Assert.Equal(0, result.GetProperty("combatants").GetArrayLength());
        }
    }
}
