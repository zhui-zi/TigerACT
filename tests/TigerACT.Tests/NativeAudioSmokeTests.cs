using TigerACT.Audio;
using TigerACT.Plugin;

internal static class NativeAudioSmokeTests
{
    public static void Run()
    {
        ValidateSettingsNormalizationAndConfigRoundTrip();
        ValidateEdgeTtsOptionsClamping();
        ValidateRoutingAndFallbackMatrix();
        ValidateEdgeTtsTransientTimeoutTolerance();
        ValidateLegacyEdgeV1AutoBypass();
        ValidateTriggernometryCoordination();
        ValidateSoundRouting();
        ValidateWasapiDeviceCatalog();
        Console.WriteLine("NativeAudioSmokeTests: all checks passed.");
    }

    private static void ValidateSettingsNormalizationAndConfigRoundTrip()
    {
        var settings = new AudioSettings
        {
            TtsBackend = (TtsBackendMode)999,
            QueuePolicy = (TtsQueuePolicy)(-1),
            MasterVolume = 250,
            TtsVolume = -10,
            SoundVolume = 150,
            BuiltInEdgeVoice = "",
            BuiltInEdgeSpeed = 500,
            BuiltInEdgePitch = 10,
            BuiltInEdgeProxy = null!,
            NativeTtsRate = 99,
            EdgeTtsSpeed = 500,
            EdgeTtsPitch = 0,
            EdgeTtsVolume = 120,
            MaxQueueLength = 0,
            OutputDeviceId = null!,
            OutputDeviceName = null!,
            NativeVoiceId = null!,
        };

        var changed = settings.Normalize();
        Assert(changed, "Out-of-range AudioSettings should report changed on Normalize().");
        Assert(settings.TtsBackend == TtsBackendMode.NativeWindows, "Invalid backend must default to offline speech.");
        var fresh = new AudioSettings();
        var freshOrder = NativeAudioManager.BuildBackendOrder(fresh);
        Assert(fresh.TtsBackend == TtsBackendMode.NativeWindows && !fresh.AllowFallback &&
               freshOrder.Count == 1 && freshOrder[0] == ResolvedTtsBackend.NativeWindows,
            "Default audio settings must route callouts to Windows only.");
        Assert(settings.QueuePolicy == TtsQueuePolicy.Queue, "Invalid queue policy should normalize to Queue.");
        Assert(settings.MasterVolume == 100, "MasterVolume should clamp to 100.");
        Assert(settings.TtsVolume == 0, "TtsVolume should clamp to 0.");
        Assert(settings.SoundVolume == 100, "SoundVolume should clamp to 100.");
        Assert(settings.BuiltInEdgeVoice == NativeEdgeTtsSynthesizer.DefaultVoice, "Empty BuiltInEdgeVoice should normalize to default.");
        Assert(settings.BuiltInEdgeSpeed == 200, "BuiltInEdgeSpeed should clamp to 200.");
        Assert(settings.BuiltInEdgePitch == 50, "BuiltInEdgePitch should clamp to 50.");
        Assert(settings.NativeTtsRate == 10, "NativeTtsRate should clamp to +10.");
        Assert(settings.EdgeTtsSpeed == 200, "EdgeTtsSpeed should clamp to 200.");
        Assert(settings.EdgeTtsPitch == 1, "EdgeTtsPitch should clamp to 1.");
        Assert(settings.EdgeTtsVolume == 100, "EdgeTtsVolume should clamp to 100.");
        Assert(settings.MaxQueueLength == 1, "MaxQueueLength should clamp to 1.");
        Assert(settings.OutputDeviceId == string.Empty, "Null OutputDeviceId should normalize to empty.");

        var config = new PluginConfiguration();
        config.Audio.TtsBackend = TtsBackendMode.NativeEdgeNeural;
        config.Audio.BuiltInEdgeVoice = "zh-CN-YunxiNeural";
        config.Audio.BuiltInEdgeSpeed = 120;
        config.Audio.BuiltInEdgePitch = 105;
        config.Audio.OutputDeviceId = "{0.0.0.00000000}.{test-device}";
        config.Audio.OutputDeviceName = "CABLE Input (VB-Audio Virtual Cable)";
        config.Audio.MasterVolume = 80;
        config.Audio.TtsVolume = 75;

        var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<PluginConfiguration>(
            Newtonsoft.Json.JsonConvert.SerializeObject(config))!;
        restored.Normalize();
        Assert(restored.Audio.TtsBackend == TtsBackendMode.NativeEdgeNeural, "JSON round-trip should preserve TtsBackend.");
        Assert(restored.Audio.BuiltInEdgeVoice == "zh-CN-YunxiNeural", "JSON round-trip should preserve BuiltInEdgeVoice.");
        Assert(restored.Audio.BuiltInEdgeSpeed == 120, "JSON round-trip should preserve BuiltInEdgeSpeed.");
        Assert(restored.Audio.OutputDeviceId == config.Audio.OutputDeviceId, "JSON round-trip should preserve OutputDeviceId.");
        Assert(Math.Abs(restored.Audio.ComputeEffectiveTtsGain() - 0.6f) < 0.001f, "Effective TTS gain should multiply Master * Tts.");
    }

    private static void ValidateEdgeTtsOptionsClamping()
    {
        var settings = new AudioSettings
        {
            MasterVolume = 50,
            EdgeTtsSpeed = 150,
            EdgeTtsPitch = 90,
            EdgeTtsVolume = 80,
        };
        var (speed, pitch, volume) = EdgeTtsDalamudClient.ClampEdgeTtsOptions(settings);
        Assert(speed == 150, $"Expected EdgeTTS speed 150, got {speed}.");
        Assert(pitch == 90, $"Expected EdgeTTS pitch 90, got {pitch}.");
        Assert(volume == 40, $"Expected EdgeTTS combined volume 40 (50% * 80%), got {volume}.");
    }

    private static void ValidateRoutingAndFallbackMatrix()
    {
        var settings = new AudioSettings { TtsBackend = TtsBackendMode.Auto, AllowFallback = true };
        var edge = new FakeEdgeTtsBridge { Status = new EdgeTtsStatus(true, true, true, "1.1.0.0", SupportsStopIpc: true) };
        var builtInEdgeAvailable = true;
        var builtInEdgeCalls = new List<string>();
        var nativeCalls = new List<string>();

        using var manager = new NativeAudioManager(
            () => settings,
            edge,
            edgeNeuralCacheDirectory: null,
            logger: null,
            useRealAudioHardware: false,
            customEdgeNeuralInvoker: (text, _) =>
            {
                if (!builtInEdgeAvailable) return false;
                builtInEdgeCalls.Add(text);
                return true;
            },
            customNativeTtsInvoker: (text, _) => { nativeCalls.Add(text); return true; },
            customSoundInvoker: null);

        // 1. Auto prefers modern EdgeTTS.Dalamud when loaded & IPC ready.
        Assert(manager.Speak("spread", "cactbot"), "Auto should succeed via modern EdgeTTS.Dalamud.");
        Assert(edge.Spoken.SequenceEqual(["spread"]), "Auto should route to modern EdgeTTS.Dalamud first.");

        edge.Status = new EdgeTtsStatus(true, false, false, "1.1.0.0", SupportsStopIpc: false);
        Assert(manager.Speak("stack", "cactbot"), "Auto should fall back to built-in Edge.");
        Assert(builtInEdgeCalls.SequenceEqual(["stack"]), "Expected one Edge utterance.");

        builtInEdgeAvailable = false;
        Assert(manager.Speak("tankbuster", "cactbot"), "Auto should fall back to Native Windows TTS.");
        Assert(nativeCalls.SequenceEqual(["tankbuster"]), "Expected Windows fallback.");

        // 4. Pinned EdgeTTS with AllowFallback=false fails cleanly when EdgeTTS is unavailable.
        settings.TtsBackend = TtsBackendMode.EdgeTtsDalamud;
        settings.AllowFallback = false;
        Assert(!manager.Speak("blocked", "cactbot"), "Strict EdgeTTS mode must fail when EdgeTTS is unavailable.");

        // 5. Runtime synthesis failure in EdgeTTS falls back to Built-in Edge Neural v2 & marks degraded backoff.
        edge.Status = new EdgeTtsStatus(true, true, true, "1.1.0.0", SupportsStopIpc: true);
        edge.ShouldThrowFailure = true;
        builtInEdgeAvailable = true;
        settings.AllowFallback = true;
        Assert(manager.Speak("recover", "cactbot"), "Failed EdgeTTS call should fall back to Built-in Edge Neural v2.");
        Assert(builtInEdgeCalls.SequenceEqual(["stack", "recover"]), "Built-in Edge Neural v2 should catch failed EdgeTTS calls.");
        Assert(manager.GetTelemetry().EdgeTtsDegraded, "Failed EdgeTTS synthesis should mark EdgeTTS degraded/backoff.");

        // 5b. While in backoff, regular callouts bypass EdgeTTS with 0ms delay.
        var attemptsBefore = edge.Attempts;
        Assert(manager.Speak("fast-fallback", "cactbot"), "Callout during EdgeTTS backoff should use fallback immediately.");
        Assert(edge.Attempts == attemptsBefore, "Callout during backoff must not re-probe EdgeTTS.");

        // 5c. UI test in EdgeTtsDalamud mode re-probes EdgeTTS and clears degraded state on recovery.
        edge.ShouldThrowFailure = false;
        Assert(manager.Speak("probe-ok", "ui-test"), "UI test should re-probe EdgeTTS even during backoff.");
        Assert(!manager.GetTelemetry().EdgeTtsDegraded, "Successful EdgeTTS probe should clear degraded state.");

        // 5d. StopAll forwards to EdgeTTS.Stop IPC as well.
        manager.StopAll();
        Assert(edge.StopCount == 1, "StopAll should forward to EdgeTTS.Stop IPC.");

        // 6. MuteAllTts suppresses all backends without error.
        settings.MuteAllTts = true;
        Assert(manager.Speak("silent", "cactbot"), "Muted TTS should return handled=true.");
    }

    private static void ValidateEdgeTtsTransientTimeoutTolerance()
    {
        var modernStatus = new EdgeTtsStatus(true, true, true, "1.0.9.0", SupportsStopIpc: true);
        var legacyStatus = new EdgeTtsStatus(true, true, true, "1.0.1.0", SupportsStopIpc: false);
        Assert(
            EdgeTtsDalamudClient.GetPreflightTimeout(modernStatus) == EdgeTtsDalamudClient.ModernSynthesisPreflightTimeout,
            "Modern EdgeTTS.Dalamud should use the longer 8s preflight timeout.");
        Assert(
            EdgeTtsDalamudClient.GetPreflightTimeout(legacyStatus) == EdgeTtsDalamudClient.LegacySynthesisPreflightTimeout,
            "Legacy v1 EdgeTTS.Dalamud should keep the fast 2.5s preflight timeout.");

        var settings = new AudioSettings { TtsBackend = TtsBackendMode.Auto, AllowFallback = true };
        var edge = new FakeEdgeTtsBridge { Status = modernStatus };
        var builtInEdgeCalls = new List<string>();

        using var manager = new NativeAudioManager(
            () => settings,
            edge,
            edgeNeuralCacheDirectory: null,
            logger: null,
            useRealAudioHardware: false,
            customEdgeNeuralInvoker: (text, _) => { builtInEdgeCalls.Add(text); return true; },
            customNativeTtsInvoker: null,
            customSoundInvoker: null);

        // 1. A single transient timeout falls back for that utterance without putting EdgeTTS into backoff.
        edge.TransientTimeout = true;
        Assert(manager.Speak("timeout-once", "cactbot"), "Transient EdgeTTS timeout should fall back cleanly.");
        Assert(builtInEdgeCalls.SequenceEqual(["timeout-once"]), "Fallback should speak the timed-out utterance.");
        Assert(!manager.GetTelemetry().EdgeTtsDegraded, "A single transient timeout must not disable EdgeTTS.Dalamud.");

        // 2. Next callout still tries EdgeTTS.Dalamud and resets the transient counter on success.
        edge.TransientTimeout = false;
        Assert(manager.Speak("next-ok", "cactbot"), "Next callout should still route to EdgeTTS.Dalamud.");
        Assert(edge.Spoken.SequenceEqual(["next-ok"]), "EdgeTTS.Dalamud should handle the next utterance directly.");

        // 3. Two consecutive transient timeouts enter short backoff to protect against sustained stalls.
        edge.TransientTimeout = true;
        Assert(manager.Speak("timeout-1", "cactbot"), "First consecutive timeout should fall back.");
        Assert(!manager.GetTelemetry().EdgeTtsDegraded, "First timeout after recovery must not enter backoff.");
        Assert(manager.Speak("timeout-2", "cactbot"), "Second consecutive timeout should fall back.");
        Assert(manager.GetTelemetry().EdgeTtsDegraded, "Two consecutive transient timeouts should enter backoff.");

        // 4. UI test in Auto mode re-probes EdgeTTS.Dalamud and clears degraded backoff on recovery.
        edge.TransientTimeout = false;
        Assert(manager.Speak("auto-ui-probe", "ui-test"), "UI test in Auto mode should re-probe EdgeTTS.Dalamud.");
        Assert(!manager.GetTelemetry().EdgeTtsDegraded, "Successful Auto-mode UI probe should clear degraded state.");
        Assert(edge.Spoken.SequenceEqual(["next-ok", "auto-ui-probe"]), "Recovered Auto-mode UI test should speak via EdgeTTS.");
    }

    private static void ValidateLegacyEdgeV1AutoBypass()
    {
        var settings = new AudioSettings { TtsBackend = TtsBackendMode.Auto, AllowFallback = true };
        var legacyEdge = new FakeEdgeTtsBridge
        {
            Status = new EdgeTtsStatus(true, true, true, "1.0.1.0", SupportsStopIpc: false),
        };
        var builtInEdgeCalls = new List<string>();

        using var manager = new NativeAudioManager(
            () => settings,
            legacyEdge,
            edgeNeuralCacheDirectory: null,
            logger: null,
            useRealAudioHardware: false,
            customEdgeNeuralInvoker: (text, _) => { builtInEdgeCalls.Add(text); return true; },
            customNativeTtsInvoker: null,
            customSoundInvoker: null);

        Assert(legacyEdge.Status.IsLegacyV1Protocol, "1.0.1.0 without EdgeTTS.Stop must be identified as legacy v1 protocol.");
        Assert(manager.Speak("left-safe", "cactbot"), "Auto mode with legacy EdgeTTS 1.0.1.0 should speak via Built-in Edge v2.");
        Assert(legacyEdge.Attempts == 0, "Auto mode must bypass legacy 1.0.1.0 without incurring a 403 timeout wait.");
        Assert(builtInEdgeCalls.SequenceEqual(["left-safe"]), "Built-in Edge v2 should handle callouts immediately.");
        Assert(manager.GetTelemetry().LastError is null, "Bypassing legacy 1.0.1.0 should produce zero errors.");
    }

    private static void ValidateTriggernometryCoordination()
    {
        var settings = new AudioSettings { TtsBackend = (TtsBackendMode)3 };
        settings.Normalize();
        Assert(settings.TtsBackend == TtsBackendMode.NativeWindows, "Unknown backends must use Windows.");
        settings.TtsBackend = TtsBackendMode.NativeEdgeNeural;
        var edge = new FakeEdgeTtsBridge { Status = new EdgeTtsStatus(true, true, true, "1.1.0.0", SupportsStopIpc: true) };
        var builtInCalls = new List<string>();
        var nativeCalls = new List<string>();

        using var manager = new NativeAudioManager(
            () => settings,
            edge,
            edgeNeuralCacheDirectory: null,
            logger: null,
            useRealAudioHardware: false,
            customEdgeNeuralInvoker: (text, _) => { builtInCalls.Add(text); return true; },
            customNativeTtsInvoker: (text, _) => { nativeCalls.Add(text); return true; },
            customSoundInvoker: null);

        Assert(manager.Speak("builtin-edge-tn", "triggernometry"),
            "NativeEdgeNeural mode should handle Triggernometry TTS on game side.");
        Assert(builtInCalls.SequenceEqual(["builtin-edge-tn"]), "Built-in Edge Neural should receive Triggernometry utterance.");

        settings.TtsBackend = TtsBackendMode.NativeWindows;
        Assert(manager.Speak("native-tn", "triggernometry"),
            "NativeWindows mode should handle Triggernometry TTS on game side.");
        Assert(nativeCalls.SequenceEqual(["native-tn"]), "Native Windows TTS should speak the utterance.");

        edge.Status = new EdgeTtsStatus(true, false, false, "1.1.0.0", SupportsStopIpc: false);
        settings.TtsBackend = TtsBackendMode.EdgeTtsDalamud;
        settings.AllowFallback = false;
        Assert(!manager.Speak("strict", "triggernometry"),
            "Unavailable pinned providers must not fall back.");
    }

    private static void ValidateSoundRouting()
    {
        var settings = new AudioSettings
        {
            OutputDeviceId = "device-vb-cable",
            MasterVolume = 80,
            SoundVolume = 50,
        };
        var played = new List<(string File, int Vol, string Device)>();

        using var manager = new NativeAudioManager(
            () => settings,
            new FakeEdgeTtsBridge(),
            edgeNeuralCacheDirectory: null,
            logger: null,
            useRealAudioHardware: false,
            customEdgeNeuralInvoker: null,
            customNativeTtsInvoker: null,
            customSoundInvoker: (file, vol, cfg) =>
            {
                played.Add((file, vol, cfg.OutputDeviceId));
                return true;
            });

        Assert(manager.PlaySoundFile("alert.wav", 70, "overlay"), "PlaySoundFile should succeed when unmuted.");
        Assert(played.Count == 1 && played[0] == ("alert.wav", 70, "device-vb-cable"),
            "PlaySoundFile should forward file, volume, and OutputDeviceId.");

        settings.MuteAllSounds = true;
        Assert(manager.PlaySoundFile("muted.wav", 100, "overlay"), "Muted PlaySoundFile should return true cleanly.");
        Assert(played.Count == 1, "Muted PlaySoundFile must not invoke the player.");
    }

    private static void ValidateWasapiDeviceCatalog()
    {
        var devices = AudioDeviceCatalog.GetActiveOutputDevices();
        using var resolved = AudioDeviceCatalog.TryResolveOutputDevice(
            "{0.0.0.00000000}.{non-existent-device-id}",
            out var fellBack);
        if (devices.Count > 0)
        {
            Assert(resolved is not null, "Disconnected device ID should fall back to the default active WASAPI device.");
            Assert(fellBack, "Fallback flag should be true when requested device ID does not exist.");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FakeEdgeTtsBridge : IEdgeTtsBridge
    {
        public EdgeTtsStatus Status { get; set; } = new(false, false, false);

        public bool ShouldThrowFailure { get; set; }

        public bool TransientTimeout { get; set; }

        public int Attempts { get; private set; }

        public int StopCount { get; private set; }

        public List<string> Spoken { get; } = [];

        public EdgeTtsStatus GetStatus() => Status;

        public Task<EdgeTtsSpeakResult> TrySpeakAsync(
            string text,
            AudioSettings settings,
            CancellationToken cancellationToken)
        {
            Attempts++;
            if (TransientTimeout)
            {
                return Task.FromResult(new EdgeTtsSpeakResult(false, "Simulated EdgeTTS slow network timeout.", IsTransient: true));
            }

            if (ShouldThrowFailure)
            {
                return Task.FromResult(new EdgeTtsSpeakResult(false, "Simulated EdgeTTS synthesis HTTP 403 fault."));
            }

            Spoken.Add(text);
            return Task.FromResult(new EdgeTtsSpeakResult(true));
        }

        public void Stop() => StopCount++;

        public bool TryOpenSettings() => Status.IsAvailable;
    }
}
