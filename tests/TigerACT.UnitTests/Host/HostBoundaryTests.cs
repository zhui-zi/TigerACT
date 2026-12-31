using System.Diagnostics;
using System.IO.Pipes;
using TigerACT.Core.Interfaces;
using TigerACT.Host;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Meter;
using TigerACT.Parser;
using TigerACT.Plugin;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class HostBoundaryTests
{
    [Fact]
    public void ExcessDiagnosticKeysShareOneCounter()
    {
        var limiter = new HostPluginBridge.DiagnosticLimiter();
        for (var i = 0; i < 2048; i++) Assert.True(limiter.ShouldReport(i.ToString(), out _));
        for (var i = 1; i <= 16; i++)
        {
            Assert.Equal(i is 1 or 2 or 3 or 4 or 8 or 16, limiter.ShouldReport($"extra-{i}", out var count));
            Assert.Equal(i, count);
        }
        Assert.True(limiter.ShouldReport("0", out var saved));
        Assert.Equal(2, saved);
    }
    [Theory]
    [InlineData("20261206")]
    [InlineData("20270101")]
    public void CurrentOpcodePayloadRemainsIntact(string version)
    {
        var payload = $$"""
            {"version":"{{version}}","data":[{"name":"InitZone","cn":"0x1234"},
             {"name":"FateInfo"},{"name":"ActorControlSelf"},{"name":"CEDirector"}]}
            """;
        Assert.Equal(payload, HostPluginBridge.NormalizeSilverDasherOpcodePayload(payload));
    }

    [Fact]
    public async Task PipeChecksActualClientAndRejectsAnotherParent()
    {
        var name = Guid.NewGuid().ToString("N");
        using var pipe = HostPipe.Create(name, PipeDirection.InOut);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var token = TestContext.Current.CancellationToken;
        await Task.WhenAll(pipe.WaitForConnectionAsync(token), client.ConnectAsync(2000, token));
        Assert.True(HostPipe.IsParent(pipe, Environment.ProcessId));
        Assert.False(HostPipe.IsParent(pipe, Environment.ProcessId + 1));
        var denied = Record.Exception(() => HostPipe.Create(name, PipeDirection.InOut));
        Assert.True(denied is UnauthorizedAccessException or IOException);
    }

    [Fact]
    public void PauseForgivenessUsesMonotonicUnitsAndStopsAtNow()
    {
        var frequency = Stopwatch.Frequency;
        Assert.Equal(2 * frequency, HostIpcClient.ForgivePause(frequency, TimeSpan.FromSeconds(1), 4 * frequency));
        Assert.Equal(4 * frequency, HostIpcClient.ForgivePause(frequency, TimeSpan.FromSeconds(5), 4 * frequency));
    }

    [Fact]
    public void DelayedNativeCommandCannotRunAfterSessionOrTokenEnds()
    {
        using var parent = new CancellationTokenSource();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(parent.Token);
        var token = linked.Token;
        Assert.True(TigerACT.Plugin.Plugin.CanRunNativeCommand(true, token));
        Assert.False(TigerACT.Plugin.Plugin.CanRunNativeCommand(false, token));
        parent.Cancel();
        linked.Dispose();
        Assert.False(TigerACT.Plugin.Plugin.CanRunNativeCommand(true, token));
    }

    [Fact]
    public async Task ConcurrentShutdownStopsParserOnce()
    {
        var parser = new Parser();
        var lifecycle = new PluginLifecycle(parser, null!, null!, new(), null!);
        var token = TestContext.Current.CancellationToken;
        await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(async () =>
        {
            if (i % 2 == 0) lifecycle.BeginShutdown();
            else await lifecycle.DisposeAsync();
        }, token)));
        Assert.Equal(1, parser.Stops);
        Assert.Throws<ObjectDisposedException>(lifecycle.Start);
    }

    private sealed class Parser : IParserEngine
    {
        public int Stops;
        public ParserStatus Status => throw new NotSupportedException();
        public Task StartAsync(CancellationToken token) => throw new NotSupportedException();
        public Task RestartAsync(CancellationToken token) => throw new NotSupportedException();
        public void ResetCurrentEncounter() => throw new NotSupportedException();
        public Task StopAsync(CancellationToken token)
        {
            Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("40000005")]
    [InlineData("40000010")]
    [InlineData("40000006")]
    public void DirectorWipeLatchesUntilCombatEnds(string command)
    {
        var tracker = new DutyWipeTracker();
        var raw = $"33|time|id|{command}|0";
        tracker.ObserveDirector(default, raw, "", true);
        Assert.False(tracker.Observe(true, false, false));
        tracker.ObserveDirector(default, raw, "", false);
        Assert.False(tracker.Observe(true, true, false));
        Assert.True(tracker.Observe(true, false, false));
        Assert.False(tracker.Observe(true, false, false));
    }

    [Fact]
    public void TerritoryLookupSurvivesMissingEnglishNames()
        => Assert.Equal("区域", ZoneNameLocalizer.ResolveByTerritory(42, "Zone",
            new Dictionary<uint, string> { [42] = "区域" }, new Dictionary<string, string>()));
}
