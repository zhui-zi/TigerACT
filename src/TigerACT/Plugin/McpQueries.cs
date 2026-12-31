using System.Text.Json.Nodes;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Processes;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private async Task ServeMcpAsync()
    {
        var token = shutdown.Token;
        try
        {
            await McpLiveServer.RunAsync(paths.ConfigDirectory, McpStatus,
                anonymize => McpLiveServer.Current(IsSessionActive() && actRuntime.IsParserRunning,
                    stateStore.GetSnapshot().Current, anonymize), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.Warning($"MCP live queries unavailable: {ex.Message}");
        }
    }

    private JsonObject McpStatus()
    {
        HostSupervisorSnapshot? host = null;
        try { host = hostSupervisor?.Snapshot; }
        catch (InvalidOperationException) { /* The host exited during sampling. */ }
        var running = actRuntime.IsParserRunning;
        var capture = actRuntime.CaptureStatus;
        var extensions = new JsonArray();
        foreach (var plugin in (host?.PluginHealth ?? []).Take(32))
            extensions.Add(new JsonObject
            {
                ["id"] = ExtensionPolicy.IsBundled(plugin.PluginId) ? plugin.PluginId : $"manual-{extensions.Count + 1}",
                ["state"] = plugin.State,
                ["exceptions"] = plugin.Exceptions,
                ["slow_calls"] = plugin.SlowCalls,
            });
        return new JsonObject
        {
            ["source"] = "live",
            ["plugin_version"] = typeof(Plugin).Assembly.GetName().Version?.ToString(),
            ["ready"] = Volatile.Read(ref ready) == 1,
            ["parser_conflict"] = Volatile.Read(ref conflictingParser) is not null || capture.DeucalionLoaded,
            ["parser_state"] = parserEngine.Status.State.ToString(),
            ["parser_running"] = running,
            ["recording"] = running && parserEngine.ActiveLogDirectory is not null,
            ["capture_backend"] = capture.ActiveBackend.ToString(),
            ["overlay_running"] = actRuntime.IsOverlayRunning,
            ["history_storage_error"] = encounterService.StorageUnavailable,
            ["progression_storage_error"] = progressionStore.StorageUnavailable,
            ["host_state"] = (host?.State ?? HostSupervisorState.Stopped).ToString(),
            ["extensions"] = extensions,
        };
    }
}
