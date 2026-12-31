using System.Threading.Channels;
using TigerACT.Infrastructure.Logging;

namespace TigerACT.Audio;

public enum ResolvedTtsBackend
{
    None,
    EdgeTtsDalamud,
    NativeEdgeNeural,
    NativeWindows,
}

public sealed class NativeAudioManager : IDisposable
{
    private const int MaxSpeechCharacters = 2000;
    private const int MaxOverlapChannels = 6;
    private const int EdgeTtsTransientFailureThreshold = 2;
    private static readonly TimeSpan EdgeTtsTransientFailureWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EdgeTtsTransientFailureBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan EdgeTtsModernHardFailureBackoff = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EdgeTtsLegacyFailureBackoff = TimeSpan.FromMinutes(3);

    private readonly Func<AudioSettings> getSettings;
    private readonly IEdgeTtsBridge edgeTts;
    private readonly PluginLogger? logger;
    private readonly NativeEdgeTtsSynthesizer? edgeNeuralSynthesizer;
    private readonly NativeWindowsSpeechSynthesizer? nativeSynthesizer;
    private readonly WasapiAudioPlayer? wasapiPlayer;
    private readonly Func<string, AudioSettings, bool>? customEdgeNeuralInvoker;
    private readonly Func<string, AudioSettings, bool>? customNativeTtsInvoker;
    private readonly Func<string, int, AudioSettings, bool>? customSoundInvoker;
    private readonly Channel<QueuedSpeechItem> nativeQueue;
    private readonly Func<string, CancellationToken, Task>? localSpeech;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task nativeQueueWorker;
    private readonly object speechControlLock = new();
    private readonly object telemetryLock = new();
    private readonly Func<string>? getUiLanguage;
    private CancellationTokenSource? localSpeechCancellation;
    private CancellationTokenSource? edgeTtsDispatchCancellation;
    private Task edgeTail = Task.CompletedTask;
    private int activeOverlapCount;
    private int disposed;

    private string? lastEngineUsed;
    private string? lastSource;
    private DateTimeOffset? lastActivityAt;
    private string? lastError;
    private bool usingFallbackDevice;
    private DateTimeOffset edgeTtsBackoffUntilUtc = DateTimeOffset.MinValue;
    private int consecutiveEdgeTtsTransientFailures;
    private DateTimeOffset lastEdgeTtsTransientFailureUtc = DateTimeOffset.MinValue;

    public NativeAudioManager(
        Func<AudioSettings> getSettings,
        IEdgeTtsBridge edgeTts,
        string? edgeNeuralCacheDirectory = null,
        PluginLogger? logger = null,
        Func<string>? getUiLanguage = null)
        : this(
            getSettings,
            edgeTts,
            edgeNeuralCacheDirectory,
            logger,
            useRealAudioHardware: true,
            customEdgeNeuralInvoker: null,
            customNativeTtsInvoker: null,
            customSoundInvoker: null,
            getUiLanguage: getUiLanguage)
    {
    }

    internal NativeAudioManager(
        Func<AudioSettings> getSettings,
        IEdgeTtsBridge edgeTts,
        string? edgeNeuralCacheDirectory,
        PluginLogger? logger,
        bool useRealAudioHardware,
        Func<string, AudioSettings, bool>? customEdgeNeuralInvoker,
        Func<string, AudioSettings, bool>? customNativeTtsInvoker,
        Func<string, int, AudioSettings, bool>? customSoundInvoker,
        Func<string>? getUiLanguage = null,
        Func<string, CancellationToken, Task>? localSpeech = null)
    {
        this.getSettings = getSettings ?? throw new ArgumentNullException(nameof(getSettings));
        this.edgeTts = edgeTts ?? throw new ArgumentNullException(nameof(edgeTts));
        this.logger = logger;
        this.customEdgeNeuralInvoker = customEdgeNeuralInvoker;
        this.customNativeTtsInvoker = customNativeTtsInvoker;
        this.customSoundInvoker = customSoundInvoker;
        this.getUiLanguage = getUiLanguage;
        this.localSpeech = localSpeech;

        if (useRealAudioHardware)
        {
            var cacheDir = string.IsNullOrWhiteSpace(edgeNeuralCacheDirectory)
                ? Path.Combine(Path.GetTempPath(), "TigerACT", "EdgeTTSCache")
                : edgeNeuralCacheDirectory;
            edgeNeuralSynthesizer = new NativeEdgeTtsSynthesizer(cacheDir);
            nativeSynthesizer = new NativeWindowsSpeechSynthesizer();
            wasapiPlayer = new WasapiAudioPlayer(RecordError);
        }

        nativeQueue = Channel.CreateBounded<QueuedSpeechItem>(new BoundedChannelOptions(AudioSettings.QueueCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });
        nativeQueueWorker = Task.Run(RunNativeQueueAsync);
    }

    public bool Speak(string text, string source = "tigeract")
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalizedText = text.Trim();
        if (normalizedText.Length > MaxSpeechCharacters)
        {
            normalizedText = normalizedText[..MaxSpeechCharacters];
        }

        var settings = SnapshotSettings();
        if (settings.MuteAllTts)
        {
            RecordActivity("Muted", source, clearError: false);
            return true;
        }

        var forceEdgePluginProbe =
            string.Equals(source, "ui-test", StringComparison.OrdinalIgnoreCase) &&
            settings.TtsBackend is TtsBackendMode.EdgeTtsDalamud or TtsBackendMode.Auto;
        if (forceEdgePluginProbe)
        {
            ClearEdgeTtsBackoff();
        }

        if (settings.QueuePolicy == TtsQueuePolicy.Interrupt) StopTts();
        var order = BuildBackendOrder(settings);
        return DispatchAcrossBackends(order, 0, normalizedText, source, settings, forceEdgePluginProbe);
    }

    public bool PlaySoundFile(string filePath, int volumePercent = 100, string source = "act")
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var settings = SnapshotSettings();
        if (settings.MuteAllSounds)
        {
            RecordActivity("Sound Muted", source, clearError: false);
            return true;
        }

        if (customSoundInvoker is not null)
        {
            var ok = customSoundInvoker(filePath, volumePercent, settings);
            if (ok)
            {
                RecordActivity("Native WASAPI Sound", source, clearError: false);
            }
            return ok;
        }

        if (wasapiPlayer is null)
        {
            return false;
        }

        var gain = settings.ComputeEffectiveSoundGain(volumePercent);
        var started = wasapiPlayer.TryPlayFile(filePath, settings.OutputDeviceId, gain, out var fellBack);
        lock (telemetryLock)
        {
            usingFallbackDevice = fellBack;
        }

        if (started)
        {
            RecordActivity("Native WASAPI Sound", source, clearError: false);
        }

        return started;
    }

    public void StopAll()
    {
        StopTts();
        StopSounds();
    }

    public void StopTts()
    {
        lock (speechControlLock)
        {
            CancelLocalSpeech();
            CancelEdgeTtsDispatch();
        }
        wasapiPlayer?.StopSpeech();
        edgeTts.Stop();
    }

    public void StopSounds()
    {
        wasapiPlayer?.StopSounds();
    }

    internal Task TestSoundAsync(CancellationToken token)
    {
        var settings = SnapshotSettings();
        if (settings.MuteAllSounds || wasapiPlayer == null) return Task.CompletedTask;
        const int rate = 24000;
        var data = new byte[rate / 2];
        for (var i = 0; i < data.Length / 2; i++)
        {
            var t = (double)i / rate;
            var value = Math.Sin(2 * Math.PI * 880 * t) * Math.Exp(-16 * t) * Math.Min(1, t * 200);
            BitConverter.TryWriteBytes(data.AsSpan(i * 2), (short)(value * 12000));
        }
        return wasapiPlayer.PlayPcmAsync(new(data, rate, 16, 1), settings.OutputDeviceId,
            settings.ComputeEffectiveSoundGain(), out _, token, isSpeech: false);
    }

    public int ClearBuiltInEdgeCache()
        => edgeNeuralSynthesizer?.ClearCache() ?? 0;

    public void ResetEdgeTtsHealth()
    {
        ClearEdgeTtsBackoff();
        lock (telemetryLock)
        {
            lastError = null;
        }
    }

    public bool TryOpenEdgeTtsSettings() => edgeTts.TryOpenSettings();

    public Task<IReadOnlyList<NativeSpeechVoiceInfo>> GetNativeVoicesAsync(
        bool includeOneCore,
        CancellationToken cancellationToken = default)
        => nativeSynthesizer is not null
            ? nativeSynthesizer.GetVoicesAsync(includeOneCore, cancellationToken)
            : Task.FromResult<IReadOnlyList<NativeSpeechVoiceInfo>>([]);

    public IReadOnlyList<AudioOutputDeviceInfo> GetOutputDevices()
        => AudioDeviceCatalog.GetActiveOutputDevices();

    public string? GetSelectedOutputDeviceId()
    {
        var settings = SnapshotSettings();
        return string.IsNullOrWhiteSpace(settings.OutputDeviceId) ? null : settings.OutputDeviceId;
    }

    public AudioRuntimeTelemetry GetTelemetry()
    {
        var settings = SnapshotSettings();
        var edgeStatus = edgeTts.GetStatus();
        var edgeDegraded = IsEdgeTtsInBackoff();
        var edgeUsable = edgeStatus.IsAvailable && !edgeDegraded &&
                         (settings.TtsBackend == TtsBackendMode.EdgeTtsDalamud || !edgeStatus.IsLegacyV1Protocol);
        var effectiveEdgeStatus = edgeUsable
            ? edgeStatus
            : edgeStatus with { IsIpcReady = false };
        var primary = ResolveActiveBackend(settings, effectiveEdgeStatus);
        var effectiveName = primary switch
        {
            ResolvedTtsBackend.EdgeTtsDalamud => "EdgeTTS.Dalamud",
            ResolvedTtsBackend.NativeEdgeNeural => "TigerACT Edge Neural (v2)",
            ResolvedTtsBackend.NativeWindows => "Native Windows TTS",
            _ => "None",
        };

        var deviceName = string.IsNullOrWhiteSpace(settings.OutputDeviceId)
            ? "System Default"
            : string.IsNullOrWhiteSpace(settings.OutputDeviceName)
                ? settings.OutputDeviceId
                : settings.OutputDeviceName;

        lock (telemetryLock)
        {
            return new AudioRuntimeTelemetry(
                settings.TtsBackend,
                effectiveName,
                edgeStatus,
                deviceName,
                usingFallbackDevice,
                Math.Max(0, nativeQueue.Reader.Count),
                lastEngineUsed,
                lastSource,
                lastActivityAt,
                lastError,
                edgeDegraded);
        }
    }

    internal static IReadOnlyList<ResolvedTtsBackend> BuildBackendOrder(AudioSettings settings)
    {
        if (!settings.AllowFallback && settings.TtsBackend != TtsBackendMode.Auto)
        {
            return settings.TtsBackend switch
            {
                TtsBackendMode.EdgeTtsDalamud => [ResolvedTtsBackend.EdgeTtsDalamud],
                TtsBackendMode.NativeEdgeNeural => [ResolvedTtsBackend.NativeEdgeNeural],
                TtsBackendMode.NativeWindows => [ResolvedTtsBackend.NativeWindows],
                _ => [ResolvedTtsBackend.NativeEdgeNeural],
            };
        }

        return settings.TtsBackend switch
        {
            TtsBackendMode.EdgeTtsDalamud =>
            [
                ResolvedTtsBackend.EdgeTtsDalamud,
                ResolvedTtsBackend.NativeEdgeNeural,
                ResolvedTtsBackend.NativeWindows,
            ],
            TtsBackendMode.NativeEdgeNeural =>
            [
                ResolvedTtsBackend.NativeEdgeNeural,
                ResolvedTtsBackend.EdgeTtsDalamud,
                ResolvedTtsBackend.NativeWindows,
            ],
            TtsBackendMode.NativeWindows =>
            [
                ResolvedTtsBackend.NativeWindows,
                ResolvedTtsBackend.NativeEdgeNeural,
                ResolvedTtsBackend.EdgeTtsDalamud,
            ],
            _ =>
            [
                ResolvedTtsBackend.EdgeTtsDalamud,
                ResolvedTtsBackend.NativeEdgeNeural,
                ResolvedTtsBackend.NativeWindows,
            ],
        };
    }

    internal static ResolvedTtsBackend ResolveActiveBackend(
        AudioSettings settings,
        EdgeTtsStatus edgeStatus)
    {
        foreach (var backend in BuildBackendOrder(settings))
        {
            switch (backend)
            {
                case ResolvedTtsBackend.EdgeTtsDalamud when edgeStatus.IsAvailable:
                    return ResolvedTtsBackend.EdgeTtsDalamud;
                case ResolvedTtsBackend.NativeEdgeNeural:
                    return ResolvedTtsBackend.NativeEdgeNeural;
                case ResolvedTtsBackend.NativeWindows:
                    return ResolvedTtsBackend.NativeWindows;
            }
        }

        return ResolvedTtsBackend.None;
    }

    private bool CanUseEdgeTtsPlugin(AudioSettings settings, bool forceProbe)
    {
        var status = edgeTts.GetStatus();
        if (!status.IsAvailable)
        {
            return false;
        }

        // In Auto mode, skip legacy EdgeTTS.Dalamud <= 1.0.1.0 (which hits HTTP 403 on uncached
        // text due to the deprecated v1 handshake) so TigerACT's built-in v2 Edge Neural engine runs
        // immediately with zero timeout lag and zero errors.
        if (settings.TtsBackend == TtsBackendMode.Auto && status.IsLegacyV1Protocol)
        {
            return false;
        }

        return forceProbe || !IsEdgeTtsInBackoff();
    }

    private bool DispatchAcrossBackends(
        IReadOnlyList<ResolvedTtsBackend> order,
        int startIndex,
        string text,
        string source,
        AudioSettings settings,
        bool forceEdgeProbe)
    {
        for (var i = startIndex; i < order.Count; i++)
        {
            var backend = order[i];
            if (backend == ResolvedTtsBackend.EdgeTtsDalamud)
            {
                if (!CanUseEdgeTtsPlugin(settings, forceEdgeProbe))
                {
                    continue;
                }

                StartEdgeTtsDispatchAsync(order, i, text, source, settings);
                return true;
            }

            if (TrySpeakWithBackendSync(backend, order, i, text, source, settings))
            {
                return true;
            }
        }

        return false;
    }

    private void StartEdgeTtsDispatchAsync(
        IReadOnlyList<ResolvedTtsBackend> order,
        int edgeIndex,
        string text,
        string source,
        AudioSettings settings)
    {
        CancellationToken dispatchToken;
        Task<EdgeTtsSpeakResult> task;
        lock (speechControlLock)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            edgeTtsDispatchCancellation ??= new CancellationTokenSource();
            dispatchToken = edgeTtsDispatchCancellation.Token;
            if (settings.QueuePolicy == TtsQueuePolicy.Queue)
            {
                task = SpeakAfterAsync(edgeTail, text, settings, dispatchToken);
                edgeTail = task;
            }
            else task = edgeTts.TrySpeakAsync(text, settings, dispatchToken);
        }
        if (task.IsCompleted)
        {
            HandleEdgeTtsResult(task, order, edgeIndex, text, source, settings, dispatchToken);
            return;
        }

        _ = task.ContinueWith(
            completed => HandleEdgeTtsResult(completed, order, edgeIndex, text, source, settings, dispatchToken),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<EdgeTtsSpeakResult> SpeakAfterAsync(Task previous, string text,
        AudioSettings settings, CancellationToken token)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        token.ThrowIfCancellationRequested();
        return await edgeTts.TrySpeakAsync(text, settings, token).ConfigureAwait(false);
    }

    private void HandleEdgeTtsResult(
        Task<EdgeTtsSpeakResult> completedTask,
        IReadOnlyList<ResolvedTtsBackend> order,
        int edgeIndex,
        string text,
        string source,
        AudioSettings settings,
        CancellationToken dispatchToken)
    {
        if (Volatile.Read(ref disposed) != 0 || dispatchToken.IsCancellationRequested)
        {
            return;
        }

        EdgeTtsSpeakResult result;
        if (completedTask.IsFaulted)
        {
            var message = completedTask.Exception?.GetBaseException().Message ?? "EdgeTTS.Dalamud failed.";
            result = new EdgeTtsSpeakResult(false, message);
        }
        else if (completedTask.IsCanceled)
        {
            result = new EdgeTtsSpeakResult(false, "EdgeTTS.Dalamud synthesis was cancelled.");
        }
        else
        {
            result = completedTask.Result;
        }

        if (result.Succeeded)
        {
            ClearEdgeTtsBackoff();
            RecordActivity("EdgeTTS.Dalamud", source, clearError: true);
            return;
        }

        var enteredBackoff = RecordEdgeTtsFailure(result.IsTransient);
        var detail = result.Error ?? "EdgeTTS.Dalamud synthesis failed.";
        RecordError(enteredBackoff
            ? detail
            : $"{detail} Falling back for this utterance without disabling EdgeTTS.Dalamud.");

        lock (speechControlLock)
        {
            if (dispatchToken.IsCancellationRequested) return;
            var liveSettings = SnapshotSettings();
            if (!liveSettings.MuteAllTts && settings.AllowFallback && edgeIndex + 1 < order.Count)
                DispatchAcrossBackends(order, edgeIndex + 1, text, source, liveSettings, forceEdgeProbe: false);
        }
    }

    private bool TrySpeakWithBackendSync(
        ResolvedTtsBackend backend,
        IReadOnlyList<ResolvedTtsBackend> order,
        int currentIndex,
        string text,
        string source,
        AudioSettings settings)
    {
        switch (backend)
        {
            case ResolvedTtsBackend.NativeEdgeNeural:
                return DispatchLocalWasapiTts(
                    useEdgeNeural: true,
                    order,
                    currentIndex,
                    text,
                    source,
                    settings);

            case ResolvedTtsBackend.NativeWindows:
                return DispatchLocalWasapiTts(
                    useEdgeNeural: false,
                    order,
                    currentIndex,
                    text,
                    source,
                    settings);

            default:
                return false;
        }
    }

    private bool DispatchLocalWasapiTts(
        bool useEdgeNeural,
        IReadOnlyList<ResolvedTtsBackend> order,
        int currentIndex,
        string text,
        string source,
        AudioSettings settings)
    {
        var engineLabel = useEdgeNeural ? "TigerACT Edge Neural (v2)" : "Native Windows TTS";
        if (useEdgeNeural && customEdgeNeuralInvoker is not null)
        {
            var ok = customEdgeNeuralInvoker(text, settings);
            if (ok)
            {
                RecordActivity(engineLabel, source, clearError: true);
            }
            return ok;
        }

        if (!useEdgeNeural && customNativeTtsInvoker is not null)
        {
            var ok = customNativeTtsInvoker(text, settings);
            if (ok)
            {
                RecordActivity(engineLabel, source, clearError: true);
            }
            return ok;
        }

        if (localSpeech == null && (wasapiPlayer is null ||
            (useEdgeNeural ? edgeNeuralSynthesizer is null : nativeSynthesizer is null)))
        {
            return false;
        }

        CancellationToken token;
        lock (speechControlLock)
        {
            if (Volatile.Read(ref disposed) != 0) return false;
            localSpeechCancellation ??= new CancellationTokenSource();
            token = localSpeechCancellation.Token;
        }
        var item = new QueuedSpeechItem(text, source, settings, useEdgeNeural, order, currentIndex, token);

        if (settings.QueuePolicy == TtsQueuePolicy.Overlap)
        {
            if (Interlocked.Increment(ref activeOverlapCount) > MaxOverlapChannels)
            {
                Interlocked.Decrement(ref activeOverlapCount);
                RecordError("Native TTS overlap limit reached; utterance dropped.");
                return false;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await PlayLocalAsync(item).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref activeOverlapCount);
                }
            });
            RecordActivity(engineLabel, source, clearError: true);
            return true;
        }

        var maxQueue = Math.Clamp(settings.MaxQueueLength, 1, AudioSettings.QueueCapacity);
        while (nativeQueue.Reader.Count >= maxQueue && nativeQueue.Reader.TryRead(out _))
        {
        }

        if (!nativeQueue.Writer.TryWrite(item))
        {
            RecordError("Native TTS queue rejected the request.");
            return false;
        }

        RecordActivity(engineLabel, source, clearError: true);
        return true;
    }

    private async Task RunNativeQueueAsync()
    {
        try
        {
            await foreach (var item in nativeQueue.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
            {
                await PlayLocalAsync(item).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PlayLocalAsync(QueuedSpeechItem item)
    {
        try
        {
            if (item.Token.IsCancellationRequested || getSettings().MuteAllTts) return;
            if (localSpeech != null) await localSpeech(item.Text, item.Token).ConfigureAwait(false);
            else await SpeakLocalItemAsync(item, item.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (item.Token.IsCancellationRequested) { }
        catch (Exception ex) { RecordError($"Native TTS playback failed: {ex.Message}"); }
    }

    private async Task SpeakLocalItemAsync(QueuedSpeechItem item, CancellationToken cancellationToken)
    {
        if (wasapiPlayer is null)
        {
            return;
        }

        var gain = item.Settings.ComputeEffectiveTtsGain();
        if (item.UseEdgeNeural)
        {
            if (edgeNeuralSynthesizer is null)
            {
                return;
            }

            var effectiveVoice = string.IsNullOrWhiteSpace(item.Settings.BuiltInEdgeVoice)
                ? NativeEdgeTtsSynthesizer.ResolveDefaultVoiceForLanguage(getUiLanguage?.Invoke())
                : item.Settings.BuiltInEdgeVoice;
            byte[] mp3;
            try
            {
                mp3 = await edgeNeuralSynthesizer.SynthesizeMp3Async(
                    item.Text,
                    effectiveVoice,
                    item.Settings.BuiltInEdgeSpeed,
                    item.Settings.BuiltInEdgePitch,
                    item.Settings.BuiltInEdgeProxy,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Fallback(item, ex);
                return;
            }

            if (mp3.Length == 0 || cancellationToken.IsCancellationRequested || getSettings().MuteAllTts)
            {
                return;
            }

            var mp3Task = wasapiPlayer.PlayMp3BytesAsync(
                mp3,
                item.Settings.OutputDeviceId,
                gain,
                out var fellBackMp3,
                cancellationToken);
            lock (telemetryLock)
            {
                usingFallbackDevice = fellBackMp3;
            }

            await mp3Task.ConfigureAwait(false);
            return;
        }

        if (nativeSynthesizer is null)
        {
            return;
        }

        PcmAudioBuffer? pcm;
        try
        {
            pcm = await nativeSynthesizer.SynthesizeAsync(
                item.Text,
                item.Settings.NativeVoiceId,
                item.Settings.NativeTtsRate,
                item.Settings.IncludeOneCoreVoices,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Fallback(item, ex);
            return;
        }

        if (pcm is null || cancellationToken.IsCancellationRequested || getSettings().MuteAllTts)
        {
            return;
        }

        var pcmTask = wasapiPlayer.PlayPcmAsync(
            pcm,
            item.Settings.OutputDeviceId,
            gain,
            out var fellBackPcm,
            cancellationToken);

        lock (telemetryLock)
        {
            usingFallbackDevice = fellBackPcm;
        }

        await pcmTask.ConfigureAwait(false);
    }

    private bool IsEdgeTtsInBackoff()
    {
        lock (telemetryLock)
        {
            return DateTimeOffset.UtcNow < edgeTtsBackoffUntilUtc;
        }
    }

    private bool RecordEdgeTtsFailure(bool isTransient)
    {
        var now = DateTimeOffset.UtcNow;
        var isLegacy = edgeTts.GetStatus().IsLegacyV1Protocol;
        lock (telemetryLock)
        {
            if (isTransient && !isLegacy)
            {
                if (now - lastEdgeTtsTransientFailureUtc > EdgeTtsTransientFailureWindow)
                {
                    consecutiveEdgeTtsTransientFailures = 0;
                }

                lastEdgeTtsTransientFailureUtc = now;
                consecutiveEdgeTtsTransientFailures++;
                if (consecutiveEdgeTtsTransientFailures < EdgeTtsTransientFailureThreshold)
                {
                    return false;
                }

                edgeTtsBackoffUntilUtc = now + EdgeTtsTransientFailureBackoff;
                return true;
            }

            consecutiveEdgeTtsTransientFailures = 0;
            lastEdgeTtsTransientFailureUtc = DateTimeOffset.MinValue;
            edgeTtsBackoffUntilUtc = now + (isLegacy ? EdgeTtsLegacyFailureBackoff : EdgeTtsModernHardFailureBackoff);
            return true;
        }
    }

    private void ClearEdgeTtsBackoff()
    {
        lock (telemetryLock)
        {
            edgeTtsBackoffUntilUtc = DateTimeOffset.MinValue;
            consecutiveEdgeTtsTransientFailures = 0;
            lastEdgeTtsTransientFailureUtc = DateTimeOffset.MinValue;
        }
    }

    private void Fallback(QueuedSpeechItem item, Exception exception)
    {
        lock (speechControlLock)
        {
            if (item.Token.IsCancellationRequested) return;
            RecordError(exception.GetBaseException().Message);
            var live = SnapshotSettings();
            if (!live.MuteAllTts && item.Settings.AllowFallback && item.CurrentIndex + 1 < item.Order.Count)
                DispatchAcrossBackends(item.Order, item.CurrentIndex + 1, item.Text, item.Source, live, forceEdgeProbe: false);
        }
    }

    private void CancelLocalSpeech()
    {
        lock (speechControlLock)
        {
            while (nativeQueue.Reader.TryRead(out _)) { }
            var previous = localSpeechCancellation;
            localSpeechCancellation = null;
            // Workers can still register with the token after cancellation.
            previous?.Cancel();
        }
    }

    private void CancelEdgeTtsDispatch()
    {
        lock (speechControlLock)
        {
            var previous = edgeTtsDispatchCancellation;
            edgeTtsDispatchCancellation = null;
            edgeTail = Task.CompletedTask;
            previous?.Cancel();
        }
    }

    private AudioSettings SnapshotSettings()
    {
        var snapshot = (getSettings() ?? new AudioSettings()).Clone();
        snapshot.Normalize();
        return snapshot;
    }

    private void RecordActivity(string engine, string source, bool clearError)
    {
        lock (telemetryLock)
        {
            lastEngineUsed = engine;
            lastSource = source;
            lastActivityAt = DateTimeOffset.UtcNow;
            if (clearError)
            {
                lastError = null;
            }
        }
    }

    private void RecordError(string message)
    {
        lock (telemetryLock)
        {
            lastError = message;
        }

        logger?.Warning($"[Audio] {message}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        nativeQueue.Writer.TryComplete();
        try { lifetime.Cancel(); } catch { }
        StopTts();
        wasapiPlayer?.Dispose();
        edgeNeuralSynthesizer?.Dispose();
        nativeSynthesizer?.Dispose();
        try { nativeQueueWorker.Wait(TimeSpan.FromSeconds(1)); } catch { }
        lifetime.Dispose();
    }

    private sealed record QueuedSpeechItem(
        string Text,
        string Source,
        AudioSettings Settings,
        bool UseEdgeNeural,
        IReadOnlyList<ResolvedTtsBackend> Order,
        int CurrentIndex,
        CancellationToken Token);
}
