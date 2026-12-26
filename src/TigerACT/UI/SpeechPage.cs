using System.Numerics;
using Dalamud.Bindings.ImGui;
using TigerACT.Audio;
using TigerACT.UI;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private sealed record AudioChoices(IReadOnlyList<(string, string)> Devices, IReadOnlyList<(string, string)> Voices);
    private volatile AudioChoices? audioChoices;
    private int refreshingAudio;
    private AudioRuntimeTelemetry? audioTelemetry;
    private long nextAudioRefresh;
    private static readonly (string, string)[] EdgeVoices = NativeEdgeTtsSynthesizer.BuiltInVoices
        .Select(p => (p.ShortName, p.DisplayName)).ToArray();

    private void RefreshAudio()
    {
        if (Interlocked.Exchange(ref refreshingAudio, 1) != 0) return;
        StartBackgroundOperation(async () =>
        {
            var devices = AudioOutput.GetOutputDevices();
            var voices = await AudioOutput.GetNativeVoicesAsync(configuration.Audio.IncludeOneCoreVoices,
                shutdown.Token).ConfigureAwait(false);
            audioChoices = new([("", "系统默认设备"), .. devices.Select(d => (d.Id, d.Name))],
                [("", "系统默认语音"), .. voices.Select(v => (v.Id, v.Name))]);
        }, () => Interlocked.Exchange(ref refreshingAudio, 0));
    }

    private void DrawSpeech()
    {
        var audio = configuration.Audio;
        if (Environment.TickCount64 >= nextAudioRefresh)
        {
            audioTelemetry = AudioOutput.GetTelemetry();
            nextAudioRefresh = Environment.TickCount64 + 1000;
            if (audioChoices == null && Interlocked.CompareExchange(ref refreshingAudio, 0, 0) == 0)
            {
                audioChoices = new([("", "系统默认设备")], [("", "系统默认语音")]);
                RefreshAudio();
            }
        }
        var options = audioChoices;

        using (var ttsCard = BeginCard("speech-tts", "语音合成"))
        {
            if (ttsCard.Open)
            {
                if (BeginGrid("##tts-core"))
                {
                    ImGui.TableNextColumn();
                    Pick("合成引擎", audio.TtsBackend, [(TtsBackendMode.NativeWindows, "Windows 离线语音"),
                        (TtsBackendMode.NativeEdgeNeural, "Edge 在线语音"),
                        (TtsBackendMode.EdgeTtsDalamud, "EdgeTTS.Dalamud"),
                        (TtsBackendMode.Auto, "自动选择")], v =>
                    {
                        AudioOutput.StopTts();
                        audio.TtsBackend = v;
                        AudioOutput.ResetEdgeTtsHealth();
                    });

                    ImGui.TableNextColumn();
                    Pick("多条提醒", audio.QueuePolicy, [(TtsQueuePolicy.Queue, "依次播放"),
                        (TtsQueuePolicy.Interrupt, "优先最新"), (TtsQueuePolicy.Overlap, "同时播放")],
                        v => audio.QueuePolicy = v);

                    if (audio.TtsBackend == TtsBackendMode.NativeWindows && options != null)
                    {
                        ImGui.TableNextColumn();
                        Pick("语音音色", audio.NativeVoiceId, options.Voices, v => audio.NativeVoiceId = v);
                        ImGui.TableNextColumn();
                        Slider("播报语速", audio.NativeTtsRate, -10, 10, v => audio.NativeTtsRate = v);
                    }
                    else if (audio.TtsBackend is TtsBackendMode.NativeEdgeNeural or TtsBackendMode.Auto)
                    {
                        ImGui.TableNextColumn();
                        Pick("语音音色", audio.BuiltInEdgeVoice, EdgeVoices, v => audio.BuiltInEdgeVoice = v);
                        ImGui.TableNextColumn();
                        Slider("播报语速", audio.BuiltInEdgeSpeed, 50, 200, v => audio.BuiltInEdgeSpeed = v, "%d%%");
                        ImGui.TableNextColumn();
                        Slider("语音音调", audio.BuiltInEdgePitch, 50, 200, v => audio.BuiltInEdgePitch = v, "%d%%");
                    }

                    if (audio.QueuePolicy == TtsQueuePolicy.Queue)
                    {
                        ImGui.TableNextColumn();
                        Slider("队列长度", audio.MaxQueueLength, 1, AudioSettings.QueueCapacity, v => audio.MaxQueueLength = v, "%d 条");
                    }
                    ImGui.EndTable();
                }

                if (audio.TtsBackend == TtsBackendMode.EdgeTtsDalamud)
                {
                    ImGui.Dummy(new Vector2(0, 2f * UiScale));
                    if (SecondaryButton("打开 EdgeTTS.Dalamud 配置") && !AudioOutput.TryOpenEdgeTtsSettings())
                        ShowMessage("EdgeTTS.Dalamud 未就绪。", true);
                }

                ImGui.Dummy(new Vector2(0, 2f * UiScale));
                Check("引擎不可用时自动切换备用引擎", audio.AllowFallback, v => audio.AllowFallback = v);
                if (audio.AllowFallback || audio.TtsBackend is TtsBackendMode.Auto or TtsBackendMode.NativeEdgeNeural or TtsBackendMode.EdgeTtsDalamud)
                    Note("启用在线语音或回退时，播报文本会发送至微软语音服务进行合成。");
            }
        }

        using (var outputCard = BeginCard("speech-output", "音频输出与试听"))
        {
            if (outputCard.Open)
            {
                if (options != null)
                {
                    var refreshW = ImGui.CalcTextSize("刷新设备").X + ImGui.GetStyle().FramePadding.X * 2 + 12f * UiScale;
                    var comboW = MathF.Max(8f, (ImGui.GetContentRegionAvail().X - refreshW - Em * 5.6f) / Em);
                    Pick("输出设备", audio.OutputDeviceId, options.Devices, v =>
                    {
                        audio.OutputDeviceId = v;
                        audio.OutputDeviceName = options.Devices.First(d => d.Item1 == v).Item2;
                    }, width: MathF.Min(22f, comboW));
                    ImGui.SameLine(0, 6f * UiScale);
                    if (ActionButton("刷新设备", Volatile.Read(ref refreshingAudio) == 0)) RefreshAudio();
                }

                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                if (BeginGrid("##audio-volumes"))
                {
                    ImGui.TableNextColumn();
                    Slider("主音量", audio.MasterVolume, 0, 100, v => audio.MasterVolume = v, "%d%%");
                    ImGui.TableNextColumn();
                    Slider("语音音量", audio.TtsVolume, 0, 100, v => audio.TtsVolume = v, "%d%%");
                    ImGui.TableNextColumn();
                    Slider("音效音量", audio.SoundVolume, 0, 100, v => audio.SoundVolume = v, "%d%%");
                    ImGui.EndTable();
                }

                ImGui.Dummy(new Vector2(0, 3f * UiScale));
                ImGui.Separator();
                ImGui.Dummy(new Vector2(0, 3f * UiScale));

                Check("静音播报", audio.MuteAllTts, v => { audio.MuteAllTts = v; if (v) AudioOutput.StopTts(); });
                ImGui.SameLine(0, 12f * UiScale);
                Check("静音音效", audio.MuteAllSounds, v => { audio.MuteAllSounds = v; if (v) AudioOutput.StopSounds(); });
                ImGui.SameLine(0, 16f * UiScale);
                if (PrimaryButton("试听播报", !audio.MuteAllTts) && !AudioOutput.Speak("分散，注意脚下", "ui-test"))
                    ShowMessage("语音播报不可用，请检查设置。", true);
                ImGui.SameLine(0, 6f * UiScale);
                if (SecondaryButton("停止播放")) AudioOutput.StopAll();

                if (audioTelemetry is { } state)
                {
                    ImGui.Dummy(new Vector2(0, 4f * UiScale));
                    DrawInsetInfoStrip("运行状态",
                        $"{state.EffectiveBackendName}   ·   {state.SelectedDeviceName}   ·   待播队列 {state.PendingQueueCount}");
                    if (!string.IsNullOrEmpty(state.LastError)) Callout(state.LastError, UiTheme.Warning);
                }
            }
        }
    }
}
