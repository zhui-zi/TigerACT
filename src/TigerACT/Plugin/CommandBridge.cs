using Dalamud.Game.Command;
using TigerACT.Audio;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Textures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using TigerACT.Core.Interfaces;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Compatibility.Cactbot;
using TigerACT.Core.Models;
using TigerACT.Core.State;
using TigerACT.Encounters;
using TigerACT.Fflogs;
using TigerACT.Fflogs.Upload;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Processes;
using TigerACT.Meter;
using TigerACT.Overlay;
using TigerACT.Parser;
using TigerACT.Protocol;
using TigerACT.UI;
using System.Threading.Channels;
using System.Numerics;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using NativeFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private void OnHostMemoryProtectionChanged(
        object? sender,
        HostMemoryProtectionEventArgs args)
    {
        if (!IsSessionActive())
        {
            return;
        }
        if (args.Snapshot.State is HostMemoryProtectionState.Normal or
            HostMemoryProtectionState.Disabled)
        {
            return;
        }

        try
        {
            _ = services.Framework.RunOnFrameworkThread(() =>
            {
                if (!IsSessionActive())
                {
                    return;
                }
                var snapshot = args.Snapshot;
                if (snapshot.State != HostMemoryProtectionState.Ignored)
                {
                    OpenPage(Page.Extensions);
                }

                var content = snapshot.State switch
                {
                    HostMemoryProtectionState.Monitoring =>
                        text.Format($"共享 ACT Host 私有内存已到 {snapshot.PrivateBytes / (1024d * 1024d * 1024d):0.00} GiB，正在确认是否持续增长；不会立即结束进程。", $"Shared ACT Host private memory reached {snapshot.PrivateBytes / (1024d * 1024d * 1024d):0.00} GiB. Monitoring sustained growth; the process will not be stopped immediately."),
                    HostMemoryProtectionState.DeferredForCombat =>
                        text.Get("共享 ACT Host 已持续超过 3 GiB。当前仍在战斗，自动回收会等到脱战。", "Shared ACT Host memory remained above 3 GiB. Automatic recovery will wait for combat to end."),
                    HostMemoryProtectionState.EmergencyCountdown =>
                        text.Get("共享 ACT Host 内存已进入紧急区间，10 秒后将尝试平滑重启；可在扩展页选择本次忽略。", "Shared ACT Host memory reached an emergency level. A graceful restart will be attempted in 10 seconds; you can ignore this session in the status window."),
                    HostMemoryProtectionState.Recycling =>
                        text.Get("正在平滑重启共享 ACT Host。Triggernometry、鲶鱼精邮差会短暂停止，未执行的延时动作或发送队列可能丢失。", "The shared ACT Host is restarting gracefully. Triggernometry and PostNamazu will pause briefly; pending delayed actions or send queues may be lost."),
                    HostMemoryProtectionState.Ignored =>
                        text.Get("本次 Host 会话已忽略自动内存回收；请留意系统剩余内存，手动重启 Host 后保护会恢复。", "Automatic memory recovery is ignored for this Host session. Watch available system memory; protection resumes after a manual Host restart."),
                    HostMemoryProtectionState.CircuitOpen =>
                        text.Get("十分钟内已自动恢复两次，本次已停止共享 ACT Host 且不再自动重启。请查看状态与日志后手动启动。", "Two automatic recoveries occurred within ten minutes. The shared ACT Host has stopped and will not restart automatically. Review the status and logs before starting it manually."),
                    _ => snapshot.Detail,
                };
                services.NotificationManager.AddNotification(new Notification
                {
                    Title = text.Get("共享 ACT Host 内存保护", "Shared ACT Host memory protection"),
                    Content = content,
                    Type = snapshot.State == HostMemoryProtectionState.CircuitOpen
                        ? NotificationType.Error
                        : NotificationType.Warning,
                });
            });
        }
        catch (Exception exception)
        {
            // A UI notification failure must not interfere with the protection state machine.
            logger.Error(exception, "Could not display the shared Host memory protection status.");
        }
    }

    private void OnPostNamazuHeadingRequested(
        object? sender,
        HostHeadingInvocation heading)
    {
        if (IsSessionActive() && sender is ActHostSupervisor host && ReferenceEquals(host, hostSupervisor) &&
            !host.GameActionToken(heading.Context).IsCancellationRequested)
        {
            Interlocked.Exchange(ref pendingPostNamazuHeading, heading);
        }
    }

    private unsafe void ApplyPendingPostNamazuHeading(DateTimeOffset now)
    {
        var pending = Interlocked.Exchange(ref pendingPostNamazuHeading, null);
        if (pending == null || hostSupervisor is not { } host ||
            host.GameActionToken(pending.Context).IsCancellationRequested) return;
        var heading = pending.Heading;
        if (now - heading.Timestamp > TimeSpan.FromSeconds(1) ||
            !float.IsFinite(heading.Heading) ||
            !configuration.IsActCapabilityAllowed(
                "postnamazu",
                ActCapability.NativeGameMemory))
        {
            return;
        }

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer is null ||
            localPlayer.Address == 0 ||
            localPlayer.Address != (nint)heading.Address)
        {
            return;
        }

        // The isolated Host supplies the address for legacy callback compatibility, but only the
        // live local-player pointer is writable. This prevents the bridge from becoming a general
        // cross-process memory-write primitive while preserving U6b's short heading updates.
        ((NativeGameObject*)localPlayer.Address)->Rotation =
            MathF.IEEERemainder(heading.Heading, MathF.Tau);
    }

    private void OnHostGenericTtsRequested(object? sender, HostTtsRequest request)
    {
        if (sender is not ActHostSupervisor host || !ReferenceEquals(host, hostSupervisor) || !IsSessionActive())
            return;
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 2000)
            return;
        var source = string.IsNullOrWhiteSpace(request.Source) ? "act-plugin" : request.Source;
        _ = AudioOutput.Speak(request.Text, source);
    }

    private void OnHostCommandRequested(object? sender, HostCommandInvocation invocation)
    {
        var queue = hostCommands;
        if (sender is not ActHostSupervisor host || !ReferenceEquals(host, hostSupervisor) ||
            !host.Accepts(invocation.Context, DateTimeOffset.UtcNow)) return;
        if (!IsSessionActive())
        {
            host.ReplyCommand(
                invocation,
                false,
                "inactive",
                "TigerACT is not active.");
            return;
        }

        if (queue?.Writer.TryWrite(invocation) == true)
        {
            return;
        }

        logger.Warning(
            $"ACT Host command broker queue is full; rejecting " +
            $"plugin={invocation.Request.PluginId} action={invocation.Request.Command}.");
        host.ReplyCommand(
            invocation,
            false,
            "busy",
            "The bounded game-side command broker queue is full.");
    }

    private void OnSilverDasherNotificationRequested(
        object? sender,
        HostSilverDasherNotification notification)
    {
        if (!IsSessionActive())
        {
            return;
        }
        try
        {
            _ = services.Framework.RunOnFrameworkThread(() =>
            {
                try
                {
                    if (!IsSessionActive())
                    {
                        return;
                    }
                    services.NotificationManager.AddNotification(new Notification
                    {
                        Title = "银山雀儿 / SilverDasher",
                        Content = string.IsNullOrWhiteSpace(notification.Detail)
                            ? notification.Message
                            : $"{notification.Message}\n{notification.Detail}",
                        Type = NotificationType.Info,
                    });
                }
                catch (Exception exception)
                {
                    logger.Error(
                        exception,
                        "Could not display the SilverDasher game-side notification.");
                }
            });
        }
        catch (Exception exception)
        {
            logger.Error(exception, "Could not display the SilverDasher game-side notification.");
        }
    }

    private async Task RunHostCommandBrokerAsync(ChannelReader<HostCommandInvocation> reader, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var invocation in reader.ReadAllAsync(cancellationToken)
                               .ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await HandleHostCommandAsync(invocation, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task HandleHostCommandAsync(
        HostCommandInvocation invocation,
        CancellationToken cancellationToken)
    {
        var host = hostSupervisor;
        var now = DateTimeOffset.UtcNow;
        if (host == null || !host.Accepts(invocation.Context, now)) return;
        try
        {
            if (!IsSessionActive())
            {
                host.ReplyCommand(invocation, false, "inactive", "TigerACT is not active.");
                return;
            }
            var game = IsReplayBlockedHostCommand(invocation.Request.Command)
                ? host.GameActionToken(invocation.Context) : CancellationToken.None;
            if (game.IsCancellationRequested)
            {
                host.ReplyCommand(invocation, false, "replay", "Blocked in an offline replay session.");
                return;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, invocation.Context.SessionToken, game);
            var remaining = invocation.Context.Deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return;
            timeout.CancelAfter(remaining);
            timeout.Token.ThrowIfCancellationRequested();
            string? resultDetail = null;
            switch (invocation.Request.Command)
            {
                case "tts":
                    var ttsPluginId = invocation.Request.PluginId;
                    var isAllowedTtsPlugin =
                        string.Equals(ttsPluginId, "triggernometry", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ttsPluginId, "silverdasher", StringComparison.OrdinalIgnoreCase);
                    if (!isAllowedTtsPlugin)
                    {
                        throw new UnauthorizedAccessException(
                            "Only Triggernometry or SilverDasher may request the TTS broker capability.");
                    }

                    if (!configuration.IsActCapabilityAllowed(
                            ttsPluginId,
                            ActCapability.TextToSpeech))
                    {
                        throw new UnauthorizedAccessException(
                            $"{ttsPluginId} TTS capability is denied.");
                    }

                    if (!invocation.Request.Arguments.TryGetValue("text", out var speech) ||
                        speech.Length is 0 or > 2000)
                    {
                        throw new InvalidDataException("TTS payload is invalid.");
                    }

                    if (!AudioOutput.Speak(speech, ttsPluginId.ToLowerInvariant()))
                        throw new InvalidOperationException("Speech output is unavailable.");
                    resultDetail = HostMessageTypes.TtsHandledByGameDetail;
                    break;
                case "triggernometry.overlay":
                    if (!string.Equals(
                            invocation.Request.PluginId,
                            "triggernometry",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException(
                            "Only Triggernometry may request the OverlayPlugin handler broker.");
                    }

                    if (!configuration.IsActCapabilityAllowed(
                            "triggernometry",
                            ActCapability.HighRiskScript))
                    {
                        throw new UnauthorizedAccessException(
                            "Triggernometry OverlayPlugin handler capability is denied.");
                    }

                    if (!invocation.Request.Arguments.TryGetValue("payload", out var overlayPayload))
                    {
                        throw new InvalidDataException(
                            "Triggernometry OverlayPlugin payload is missing.");
                    }

                    resultDetail = await actRuntime
                        .CallOverlayHandlerAsync(overlayPayload, timeout.Token)
                        .ConfigureAwait(false);
                    break;
                case "postnamazu.chat":
                    if (!string.Equals(
                            invocation.Request.PluginId,
                            "postnamazu",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException(
                            "Only PostNamazu may request the game-command broker capability.");
                    }

                    if (!configuration.IsActCapabilityAllowed(
                            "postnamazu",
                            ActCapability.GameCommand))
                    {
                        throw new UnauthorizedAccessException(
                            "PostNamazu game-command capability is denied.");
                    }

                    if (!invocation.Request.Arguments.TryGetValue("text", out var command))
                    {
                        throw new InvalidDataException("PostNamazu command payload is missing.");
                    }

                    ValidatePostNamazuCommand(command);
                    await NativePostNamazuBridge
                        .SendCommandAsync(command, timeout.Token)
                        .ConfigureAwait(false);
                    break;
                case "postnamazu.mark":
                case "postnamazu.place":
                case "postnamazu.pictoact":
                case "postnamazu.hint":
                case "postnamazu.warn":
                case "postnamazu.lockon":
                case "postnamazu.preset":
                case "postnamazu.sendkey":
                    if (!string.Equals(
                            invocation.Request.PluginId,
                            "postnamazu",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException(
                            "Only PostNamazu may request the marking broker capability.");
                    }

                    if (!configuration.IsActCapabilityAllowed(
                            "postnamazu",
                            ActCapability.GameCommand))
                    {
                        throw new UnauthorizedAccessException(
                            "PostNamazu game-command capability is denied.");
                    }

                    if (!invocation.Request.Arguments.TryGetValue("payload", out var payload))
                    {
                        throw new InvalidDataException("PostNamazu semantic payload is missing.");
                    }

                    if (invocation.Request.Command == "postnamazu.mark")
                    {
                        await NativePostNamazuBridge
                            .SendMarkAsync(payload, timeout.Token)
                            .ConfigureAwait(false);
                    }
                    else if (invocation.Request.Command == "postnamazu.place")
                    {
                        await NativePostNamazuBridge
                            .SendWaymarksAsync(payload, timeout.Token)
                            .ConfigureAwait(false);
                    }
                    else if (invocation.Request.Command == "postnamazu.pictoact")
                    {
                        if (!configuration.IsActCapabilityAllowed(
                                "postnamazu",
                                ActCapability.NativeGameMemory))
                        {
                            throw new UnauthorizedAccessException(
                                "PostNamazu native game-memory capability is denied.");
                        }

                        // The Host broker runs in the background, while PictoACT parsing may
                        // resolve game objects and native VFX creation always touches game state.
                        await services.Framework
                            .RunOnFrameworkThread(() =>
                            {
                                // A timed-out callback can remain queued for a later frame;
                                // reject it before it can touch an overlay being disposed.
                                timeout.Token.ThrowIfCancellationRequested();
                                (pictoActOverlay ??= createPictoOverlay()).Apply(payload);
                            })
                            .WaitAsync(timeout.Token)
                            .ConfigureAwait(false);
                    }
                    else if (invocation.Request.Command is
                             "postnamazu.hint" or
                             "postnamazu.warn" or
                             "postnamazu.lockon")
                    {
                        if (!configuration.IsActCapabilityAllowed(
                                "postnamazu",
                                ActCapability.NativeGameMemory))
                        {
                            throw new UnauthorizedAccessException(
                                "PostNamazu native game-memory capability is denied.");
                        }

                        await services.Framework
                            .RunOnFrameworkThread(() =>
                            {
                                // A request may time out while waiting for the next game frame.
                                // Never execute its native pointer after the Host has abandoned it.
                                timeout.Token.ThrowIfCancellationRequested();
                                if (invocation.Request.Command == "postnamazu.lockon")
                                {
                                    (triggernometryNativeBridge ??= createNativeBridge()).CreateLockOn(payload);
                                }
                                else
                                {
                                    (triggernometryNativeBridge ??= createNativeBridge()).ShowGimmickHint(
                                        payload,
                                        invocation.Request.Command == "postnamazu.hint");
                                }
                            })
                            .WaitAsync(timeout.Token)
                            .ConfigureAwait(false);
                    }
                    else if (invocation.Request.Command == "postnamazu.preset")
                    {
                        await NativePostNamazuBridge
                            .SendPresetAsync(payload, timeout.Token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await NativePostNamazuBridge
                            .SendKeyAsync(payload, timeout.Token)
                            .ConfigureAwait(false);
                    }

                    break;
                default:
                    throw new UnauthorizedAccessException(
                        $"Unknown Host command '{invocation.Request.Command}' is denied.");
            }

            logger.Information(
                $"ACT Host command broker allowed plugin={invocation.Request.PluginId} " +
                $"action={invocation.Request.Command}.");

            host.ReplyCommand(
                invocation,
                true,
                "completed",
                resultDetail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested ||
            !host.Accepts(invocation.Context, DateTimeOffset.UtcNow) || host.ReplaySession != null)
        {
        }
        catch (Exception ex)
        {
            logger.Error(ex, $"ACT Host command '{invocation.Request.Command}' was rejected.");
            host.ReplyCommand(
                invocation,
                false,
                "denied",
                ex.Message);
        }
    }

    private static void ValidatePostNamazuCommand(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (!command.StartsWith('/'))
        {
            throw new InvalidDataException(
                "PostNamazu commands must begin with '/'.");
        }
    }

}
