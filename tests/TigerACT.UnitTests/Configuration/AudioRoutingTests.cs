using TigerACT.Audio;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "audio")]
public sealed class AudioRoutingTests : IDisposable
{
    private readonly AudioSettings settings = new() { TtsBackend = TtsBackendMode.Auto, AllowFallback = true };
    private readonly EdgeBridge edge = new();
    private readonly List<string> builtInCalls = [];
    private readonly List<string> windowsCalls = [];
    private readonly List<(string File, int Volume, string Device)> sounds = [];
    private readonly NativeAudioManager manager;
    private bool builtInAvailable = true;

    public AudioRoutingTests()
    {
        manager = new NativeAudioManager(
            () => settings,
            edge,
            edgeNeuralCacheDirectory: null,
            logger: null,
            useRealAudioHardware: false,
            customEdgeNeuralInvoker: (text, _) =>
            {
                if (!builtInAvailable) return false;
                builtInCalls.Add(text);
                return true;
            },
            customNativeTtsInvoker: (text, _) => { windowsCalls.Add(text); return true; },
            customSoundInvoker: (file, volume, config) =>
            {
                sounds.Add((file, volume, config.OutputDeviceId));
                return true;
            });
    }

    public void Dispose() => manager.Dispose();

    [Fact]
    public void AutoAdaptsToChangesInBackendAvailability()
    {
        Assert.True(manager.Speak("spread", "cactbot"));
        Assert.Equal("spread", Assert.Single(edge.Spoken));

        edge.Status = new EdgeTtsStatus(true, false, false, "1.1.0.0");
        Assert.True(manager.Speak("stack", "cactbot"));
        Assert.Equal("stack", Assert.Single(builtInCalls));

        builtInAvailable = false;
        Assert.True(manager.Speak("tankbuster", "cactbot"));
        Assert.Equal("tankbuster", Assert.Single(windowsCalls));
    }

    [Theory]
    [InlineData("cactbot")]
    [InlineData("triggernometry")]
    public void StrictEdgeModeDoesNotFallBackWhenUnavailable(string source)
    {
        settings.TtsBackend = TtsBackendMode.EdgeTtsDalamud;
        settings.AllowFallback = false;
        edge.Status = new EdgeTtsStatus(true, false, false, "1.1.0.0");

        Assert.False(manager.Speak("blocked", source));
        Assert.Empty(builtInCalls);
        Assert.Empty(windowsCalls);
    }

    [Fact]
    public void HardFailureBypassesEdgeUntilSuccessfulManualProbe()
    {
        settings.TtsBackend = TtsBackendMode.EdgeTtsDalamud;
        edge.Result = new EdgeTtsSpeakResult(false, "Simulated synthesis failure.");

        Assert.True(manager.Speak("recover", "cactbot"));
        Assert.Equal("recover", Assert.Single(builtInCalls));
        Assert.True(manager.GetTelemetry().EdgeTtsDegraded);

        var attempts = edge.Attempts;
        Assert.True(manager.Speak("fast-fallback", "cactbot"));
        Assert.Equal(attempts, edge.Attempts);
        Assert.Equal(new[] { "recover", "fast-fallback" }, builtInCalls);

        edge.Result = new EdgeTtsSpeakResult(true);
        Assert.True(manager.Speak("probe-ok", "ui-test"));
        Assert.False(manager.GetTelemetry().EdgeTtsDegraded);
        Assert.Equal("probe-ok", Assert.Single(edge.Spoken));
    }

    [Fact]
    public void OnlyConsecutiveTimeoutsEnterBackoffAndProbeRestoresEdge()
    {
        edge.Status = new EdgeTtsStatus(true, true, true, "1.0.9.0", SupportsStopIpc: true);
        var timeout = new EdgeTtsSpeakResult(false, "Simulated timeout.", IsTransient: true);
        edge.Result = timeout;
        Assert.True(manager.Speak("timeout-once", "cactbot"));
        Assert.Equal("timeout-once", Assert.Single(builtInCalls));
        Assert.False(manager.GetTelemetry().EdgeTtsDegraded);

        edge.Result = new EdgeTtsSpeakResult(true);
        Assert.True(manager.Speak("next-ok", "cactbot"));
        Assert.Equal("next-ok", Assert.Single(edge.Spoken));

        edge.Result = timeout;
        Assert.True(manager.Speak("timeout-1", "cactbot"));
        Assert.False(manager.GetTelemetry().EdgeTtsDegraded);
        Assert.True(manager.Speak("timeout-2", "cactbot"));
        Assert.True(manager.GetTelemetry().EdgeTtsDegraded);
        Assert.Equal(new[] { "timeout-once", "timeout-1", "timeout-2" }, builtInCalls);

        edge.Result = new EdgeTtsSpeakResult(true);
        Assert.True(manager.Speak("auto-ui-probe", "ui-test"));
        Assert.False(manager.GetTelemetry().EdgeTtsDegraded);
        Assert.Equal(new[] { "next-ok", "auto-ui-probe" }, edge.Spoken);
    }

    [Fact]
    public void AutoBypassesLegacyEdgeWithoutAnError()
    {
        edge.Status = new EdgeTtsStatus(true, true, true, "1.0.1.0", SupportsStopIpc: false);

        Assert.True(edge.Status.IsLegacyV1Protocol);
        Assert.True(manager.Speak("left-safe", "cactbot"));
        Assert.Equal(0, edge.Attempts);
        Assert.Equal("left-safe", Assert.Single(builtInCalls));
        Assert.Null(manager.GetTelemetry().LastError);
    }

    [Fact]
    public void TriggernometryHonorsTheSelectedSpeechEngine()
    {
        settings.AllowFallback = false;
        settings.TtsBackend = TtsBackendMode.NativeEdgeNeural;
        Assert.True(manager.Speak("builtin-edge-tn", "triggernometry"));
        Assert.Equal("builtin-edge-tn", Assert.Single(builtInCalls));

        settings.TtsBackend = TtsBackendMode.NativeWindows;
        Assert.True(manager.Speak("native-tn", "triggernometry"));
        Assert.Equal("native-tn", Assert.Single(windowsCalls));
        Assert.Empty(edge.Spoken);
    }

    [Fact]
    public void StopAllForwardsToEdgeAndMutedSpeechInvokesNoProvider()
    {
        settings.TtsBackend = TtsBackendMode.EdgeTtsDalamud;
        manager.StopAll();
        Assert.Equal(1, edge.StopCount);

        settings.MuteAllTts = true;
        Assert.True(manager.Speak("silent", "cactbot"));
        Assert.Equal(0, edge.Attempts);
        Assert.Empty(builtInCalls);
        Assert.Empty(windowsCalls);
    }

    [Theory]
    [InlineData(TtsQueuePolicy.Overlap)]
    [InlineData(TtsQueuePolicy.Queue)]
    [InlineData(TtsQueuePolicy.Interrupt)]
    public async Task StopCancelsPendingSynthesisAndAllowsNewSpeech(TtsQueuePolicy policy)
    {
        settings.TtsBackend = TtsBackendMode.NativeWindows;
        settings.QueuePolicy = policy;
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new NativeAudioManager(() => settings, edge, null, null, false, null, null, null,
            localSpeech: (text, token) =>
            {
                if (text == "old")
                {
                    started.TrySetResult(token);
                    return Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                resumed.TrySetResult(text == "new" && !token.IsCancellationRequested);
                return Task.CompletedTask;
            });
        Assert.True(output.Speak("old"));
        var pending = await started.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        if (policy == TtsQueuePolicy.Queue) Assert.True(output.Speak("queued"));
        output.StopTts();
        Assert.True(pending.IsCancellationRequested);
        Assert.True(output.Speak("new"));
        Assert.True(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void SoundRoutingForwardsDeviceAndVolumeUntilMuted()
    {
        settings.OutputDeviceId = "device-vb-cable";
        settings.MasterVolume = 80;
        settings.SoundVolume = 50;

        Assert.True(manager.PlaySoundFile("alert.wav", 70, "overlay"));
        Assert.Equal(("alert.wav", 70, "device-vb-cable"), Assert.Single(sounds));

        settings.MuteAllSounds = true;
        Assert.True(manager.PlaySoundFile("muted.wav", 100, "overlay"));
        Assert.Single(sounds);
    }

    [Fact]
    public async Task EdgeQueueWaitsAndInterruptCancelsBothPendingCalls()
    {
        settings.TtsBackend = TtsBackendMode.EdgeTtsDalamud;
        settings.QueuePolicy = TtsQueuePolicy.Queue;
        edge.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(manager.Speak("first"));
        Assert.True(manager.Speak("second"));
        Assert.Equal(1, edge.Attempts);
        var firstToken = edge.Token;
        settings.QueuePolicy = TtsQueuePolicy.Interrupt;
        var pending = edge.Pending;
        edge.Pending = null;
        Assert.True(manager.Speak("third"));
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Equal(1, edge.StopCount);
        pending.SetResult(new(true));
        await pending.Task;
        Assert.Equal(2, edge.Attempts);
        Assert.False(edge.Token.IsCancellationRequested);
        manager.Dispose();
        Assert.True(edge.Token.IsCancellationRequested);
        Assert.Equal(2, edge.StopCount);
    }

    [Fact]
    public void StopBeforePlayDoesNotStartDevice()
    {
        var gate = new WasapiAudioPlayer.PlaybackGate();
        Assert.True(gate.Stop(out var playing));
        Assert.False(playing);
        Assert.False(gate.Start(CancellationToken.None, () => Assert.Fail("Started after stop")));
        Assert.False(new WasapiAudioPlayer.PlaybackGate().Start(new(true), () => Assert.Fail("Started after cancellation")));
    }
    private sealed class EdgeBridge : IEdgeTtsBridge
    {
        public TaskCompletionSource<EdgeTtsSpeakResult>? Pending { get; set; }
        public CancellationToken Token { get; private set; }
        public EdgeTtsStatus Status { get; set; } = new(true, true, true, "1.1.0.0", SupportsStopIpc: true);
        public EdgeTtsSpeakResult Result { get; set; } = new(true);
        public int Attempts { get; private set; }
        public int StopCount { get; private set; }
        public List<string> Spoken { get; } = [];

        public EdgeTtsStatus GetStatus() => Status;

        public Task<EdgeTtsSpeakResult> TrySpeakAsync(string text, AudioSettings settings, CancellationToken cancellationToken)
        {
            Attempts++;
            Token = cancellationToken;
            if (Pending != null) return Pending.Task;
            if (Result.Succeeded) Spoken.Add(text);
            return Task.FromResult(Result);
        }

        public void Stop() => StopCount++;
        public bool TryOpenSettings() => Status.IsAvailable;
    }
}
