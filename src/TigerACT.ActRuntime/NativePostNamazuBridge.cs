using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TigerACT.ActRuntime;

public static class NativePostNamazuBridge
{
    private static readonly object SyncRoot = new();
    private static IFramework? framework;
    private static IPluginLog? log;
    private static Func<string, uint?>? actorIdResolver;
    private static Func<bool>? inCombat;
    private static PostNamazuWaymarkSnapshot[]? savedWaymarks;

    internal static void Configure(
        IFramework frameworkService,
        IPluginLog pluginLog,
        Func<string, uint?> resolveActorId,
        Func<bool> isInCombat)
    {
        framework = frameworkService;
        log = pluginLog;
        actorIdResolver = resolveActorId;
        inCombat = isInCombat;
        savedWaymarks = null;
    }

    internal static void Reset()
    {
        lock (SyncRoot)
        {
            framework = null;
            log = null;
            actorIdResolver = null;
            inCombat = null;
            savedWaymarks = null;
        }
    }

    public static unsafe Task SendCommandAsync(
        string command,
        CancellationToken cancellationToken)
    {
        CompatibilityPermissionBroker.Demand("postnamazu", ActCapability.GameCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (!command.StartsWith('/'))
        {
            throw new ArgumentException("PostNamazu only permits game commands beginning with '/'.", nameof(command));
        }

        if (command.StartsWith("//", StringComparison.Ordinal))
        {
            command = command[1..];
        }

        return RunOnFrameworkThreadAsync(() =>
        {
            var uiModule = UIModule.Instance();
            if (uiModule is null)
            {
                throw new InvalidOperationException("FFXIV UIModule is unavailable.");
            }

            using var message = new Utf8String(command);
            ExecuteCommandInner(uiModule, &message);
        }, cancellationToken);
    }

    internal static unsafe void ExecuteCommandInner(UIModule* uiModule, Utf8String* message)
    {
        var shellModule = uiModule->GetRaptureShellModule();
        if (shellModule is null)
        {
            throw new InvalidOperationException("FFXIV RaptureShellModule is unavailable.");
        }

        // PostNamazu command uses the inner shell entry: unknown commands are
        // silent and do not alter chat history or interrupt a running macro.
        // Keep the native dispatcher (including Dalamud's plugin-command hooks);
        // normalcommand retains its upstream outer chat-entry implementation.
        shellModule->ExecuteCommandInner(message, uiModule);
    }

    public static Task SendMarkAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        CompatibilityPermissionBroker.Demand("postnamazu", ActCapability.GameCommand);
        var request = PostNamazuSemanticActions.ParseMark(payload);
        if (!request.LocalOnly)
        {
            CompatibilityPermissionBroker.Demand(
                "postnamazu",
                ActCapability.NativeGameMemory);
        }

        return RunOnFrameworkThreadAsync(() => ApplyMark(request), cancellationToken);
    }

    public static Task SendWaymarksAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        CompatibilityPermissionBroker.Demand("postnamazu", ActCapability.GameCommand);
        var request = PostNamazuSemanticActions.ParseWaymarks(payload);
        if (RequiresNativeGameMemory(request))
        {
            CompatibilityPermissionBroker.Demand(
                "postnamazu",
                ActCapability.NativeGameMemory);
        }

        return RunOnFrameworkThreadAsync(() => ApplyWaymarks(request), cancellationToken);
    }

    public static Task SendPresetAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        CompatibilityPermissionBroker.Demand("postnamazu", ActCapability.GameCommand);
        CompatibilityPermissionBroker.Demand("postnamazu", ActCapability.NativeGameMemory);
        var request = PostNamazuSemanticActions.ParsePreset(payload);
        return RunOnFrameworkThreadAsync(() => ApplyPreset(request), cancellationToken);
    }

    public static Task SendKeyAsync(
        string payload,
        CancellationToken cancellationToken)
    {
        CompatibilityPermissionBroker.Demand("postnamazu", ActCapability.GameCommand);
        var keyCode = PostNamazuSemanticActions.ParseKeyCode(payload);
        return RunOnFrameworkThreadAsync(() => SendKeyCode(keyCode), cancellationToken);
    }

    private static unsafe void ApplyMark(PostNamazuMarkAction request)
    {
        if (!request.LocalOnly)
        {
            throw new InvalidOperationException(
                "Public head markers must use the original PostNamazu native runtime. " +
                "The restricted semantic bridge only supports local-only head markers.");
        }

        var actorId = ResolveActorId(request);
        var controller = MarkingController.Instance();
        if (controller is null)
        {
            throw new InvalidOperationException("FFXIV MarkingController is unavailable.");
        }

        controller->Markers[request.MarkerIndex] = (GameObjectId)(ulong)actorId;
    }

    internal static bool RequiresNativeGameMemory(PostNamazuWaymarkAction request)
        => request.Operation switch
        {
            PostNamazuWaymarkOperation.Apply => !request.LocalOnly,
            PostNamazuWaymarkOperation.Save or
                PostNamazuWaymarkOperation.Load or
                PostNamazuWaymarkOperation.Publicize => true,
            PostNamazuWaymarkOperation.ClearLocal or
                PostNamazuWaymarkOperation.Reset => false,
            _ => throw new InvalidDataException(
                $"Unknown PostNamazu waymark operation {request.Operation}."),
        };

    private static unsafe void ApplyWaymarks(PostNamazuWaymarkAction request)
    {
        if (IsPublicWaymarkOperation(request) && inCombat?.Invoke() == true)
        {
            // PostNamazu deliberately ignores public field-marker writes during combat.
            // Preserve that safety contract even though the semantic bridge uses game APIs.
            log?.Information(
                "PostNamazu public waymark request was ignored because the player is in combat.");
            return;
        }

        var controller = MarkingController.Instance();
        if (controller is null)
        {
            throw new InvalidOperationException("FFXIV MarkingController is unavailable.");
        }

        switch (request.Operation)
        {
            case PostNamazuWaymarkOperation.ClearLocal:
                for (var index = 0; index < 8; index++)
                {
                    controller->FieldMarkers[index] = default;
                }
                return;
            case PostNamazuWaymarkOperation.Save:
                savedWaymarks = ReadCurrentWaymarks(controller);
                return;
            case PostNamazuWaymarkOperation.Load:
                if (savedWaymarks is not null)
                {
                    WriteLocalWaymarks(controller, savedWaymarks);
                }
                return;
            case PostNamazuWaymarkOperation.Reset:
                savedWaymarks = null;
                return;
            case PostNamazuWaymarkOperation.Publicize:
                var currentWaymarks = ReadCurrentWaymarks(controller);
                if (currentWaymarks.All(marker => !marker.Active))
                {
                    _ = GameMain.ExecuteCommand(313);
                    return;
                }

                foreach (var marker in currentWaymarks)
                {
                    ApplyPublicWaymark(marker.Index, marker.Active, marker.Position);
                }
                return;
            case PostNamazuWaymarkOperation.Apply:
                break;
            default:
                throw new InvalidDataException(
                    $"Unknown PostNamazu waymark operation {request.Operation}.");
        }

        if (!request.LocalOnly && request.Updates.Count == 8 &&
            request.Updates.All(update => !update.Active))
        {
            _ = GameMain.ExecuteCommand(313);
            return;
        }

        foreach (var update in request.Updates)
        {
            if (request.LocalOnly)
            {
                ref var marker = ref controller->FieldMarkers[update.Index];
                marker.Position = update.Position;
                marker.X = checked((int)(update.Position.X * 1000));
                marker.Y = checked((int)(update.Position.Y * 1000));
                marker.Z = checked((int)(update.Position.Z * 1000));
                marker.Active = update.Active;
                continue;
            }

            ApplyPublicWaymark(update.Index, update.Active, update.Position);
        }
    }

    internal static bool IsPublicWaymarkOperation(PostNamazuWaymarkAction request)
        => request.Operation == PostNamazuWaymarkOperation.Publicize ||
           request is
           {
               Operation: PostNamazuWaymarkOperation.Apply,
               LocalOnly: false,
           };

    private static unsafe PostNamazuWaymarkSnapshot[] ReadCurrentWaymarks(
        MarkingController* controller)
    {
        var result = new PostNamazuWaymarkSnapshot[8];
        for (var index = 0; index < result.Length; index++)
        {
            ref var marker = ref controller->FieldMarkers[index];
            result[index] = new PostNamazuWaymarkSnapshot(
                index,
                marker.Active,
                marker.Position);
        }

        return result;
    }

    private static unsafe void WriteLocalWaymarks(
        MarkingController* controller,
        IReadOnlyList<PostNamazuWaymarkSnapshot> markers)
    {
        foreach (var update in markers)
        {
            ref var marker = ref controller->FieldMarkers[update.Index];
            marker.Position = update.Position;
            marker.X = checked((int)(update.Position.X * 1000));
            marker.Y = checked((int)(update.Position.Y * 1000));
            marker.Z = checked((int)(update.Position.Z * 1000));
            marker.Active = update.Active;
        }
    }

    private static unsafe void ApplyPublicWaymark(int index, bool active, System.Numerics.Vector3 position)
    {
        _ = active
            ? GameMain.ExecuteCommand(
                317,
                index,
                unchecked((int)(position.X * 1000)),
                unchecked((int)(position.Y * 1000)),
                unchecked((int)(position.Z * 1000)))
            : GameMain.ExecuteCommand(318, index);
    }

    private static unsafe void ApplyPreset(PostNamazuPresetAction request)
    {
        var module = FieldMarkerModule.Instance();
        if (module is null)
        {
            throw new InvalidOperationException("FFXIV FieldMarkerModule is unavailable.");
        }

        var mapId = request.MapId;
        if (mapId is 0 or > 2000)
        {
            var gameMain = GameMain.Instance();
            mapId = gameMain is null ? (ushort)0 : gameMain->CurrentContentFinderConditionId;
        }

        if (mapId == 0)
        {
            throw new InvalidOperationException(
                "PostNamazu preset and current ContentFinderCondition ID are both invalid.");
        }

        ref var preset = ref module->Presets[request.Slot - 1];
        preset.ActiveMarkers = 0;
        foreach (var marker in request.Markers)
        {
            preset.Markers[marker.Index] = new GamePresetPoint
            {
                X = marker.Active ? unchecked((int)(marker.Position.X * 1000)) : 0,
                Y = marker.Active ? unchecked((int)(marker.Position.Y * 1000)) : 0,
                Z = marker.Active ? unchecked((int)(marker.Position.Z * 1000)) : 0,
            };
            preset.SetMarkerActive(marker.Index, marker.Active);
        }

        preset.ContentFinderConditionId = mapId;
        preset.Timestamp = unchecked((int)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private static void SendKeyCode(int keyCode)
    {
        using var process = Process.GetCurrentProcess();
        var window = process.MainWindowHandle;
        if (window == nint.Zero)
        {
            throw new InvalidOperationException("FFXIV main window is unavailable.");
        }

        _ = SendMessage(window, 0x0100, keyCode, 0);
        _ = SendMessage(window, 0x0101, keyCode, 0);
    }

    private static uint ResolveActorId(PostNamazuMarkAction request)
    {
        if (request.ActorId is { } actorId)
        {
            return actorId;
        }

        var name = request.ActorName
                   ?? throw new InvalidDataException("PostNamazu actor name is missing.");
        return actorIdResolver?.Invoke(name)
               ?? throw new InvalidOperationException($"Could not find FFXIV actor '{name}'.");
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    private static async Task RunOnFrameworkThreadAsync(
        Action action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var currentFramework = framework
            ?? throw new InvalidOperationException("The Dalamud framework bridge is not configured.");
        cancellationToken.ThrowIfCancellationRequested();
        if (currentFramework.IsInFrameworkUpdateThread)
        {
            action();
            return;
        }

        await currentFramework.RunOnFrameworkThread(() =>
            {
                // Prevent a command that timed out in the Broker from running
                // later when the framework queue finally resumes.
                cancellationToken.ThrowIfCancellationRequested();
                action();
            })
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed record PostNamazuWaymarkSnapshot(
        int Index,
        bool Active,
        System.Numerics.Vector3 Position);
}
