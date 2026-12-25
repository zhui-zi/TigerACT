using System.Collections.Concurrent;
using TigerACT.Compatibility.PluginHost;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private readonly ConcurrentDictionary<string, string> updateNotes = new();

    private void RecordUpdate(string id, string? warning)
    {
        if (warning == null) updateNotes.TryRemove(id, out _);
        else updateNotes[id] = warning;
    }

    private async Task<ExtensionBackup[]> RefreshInstalledAsync(CancellationToken token)
    {
        if (!IsSessionActive() || configuration.BundledPluginDisclosureKeys.Count == 0) return [];
        var jobs = bundledPluginManager.Plugins
            .Where(p => !configuration.DisabledActPluginIds.Contains(p.Id) &&
                configuration.BundledPluginDisclosureKeys.ContainsKey(p.Id))
            .Select(RefreshOne).ToArray();
        var results = await Task.WhenAll(jobs).ConfigureAwait(false);
        return results.OfType<ExtensionBackup>().ToArray();

        async Task<ExtensionBackup?> RefreshOne(BundledActPluginDescriptor plugin)
        {
            var operation = new ExtensionOperation();
            if (!BeginExtensionOperation(plugin.Id, operation)) return null;
            var applying = false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            async Task BeginApply()
            {
                operation.Set("等待中");
                await changes.WaitAsync(timeout.Token).ConfigureAwait(false);
                applying = true;
                if (!IsSessionActive()) throw new OperationCanceledException("ACT session ended.");
            }
            try
            {
                var backup = await bundledPluginManager.InstallAsync(plugin, timeout.Token, BeginApply,
                    operation, automatic: true).ConfigureAwait(false);
                if (applying) SaveConfiguration();
                RecordUpdate(plugin.Id, operation.UpdateWarning);
                return backup;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.Warning($"Update for {plugin.Id} failed: {ex.GetBaseException().Message}");
                RecordUpdate(plugin.Id, "更新失败 · " + ex.GetBaseException().Message);
                return null;
            }
            finally
            {
                if (applying) changes.Release();
                extensionOperations.TryRemove(plugin.Id, out _);
            }
        }
    }

    private async Task StartUpdatedExtensionsAsync(ExtensionBackup[] backups, CancellationToken token,
        ExtensionOperation? operation = null)
    {
        if (backups.Length == 0)
        {
            await LoadExtensionsAsync(token, operation != null).ConfigureAwait(false);
            return;
        }

        Exception? startupError = null;
        try { await LoadExtensionsAsync(token, operation != null).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested) { startupError = ex; }
        if (!IsSessionActive()) return;
        var host = hostSupervisor;
        var failed = backups.Where(b => host?.IsRunning != true ||
            host.Snapshot.PluginStages.Any(stage => stage.PluginId.Equals(b.Id, StringComparison.OrdinalIgnoreCase) &&
                stage.Stage is "Assembly load" or "InitPlugin" && stage.State == "failed")).ToArray();
        if (failed.Length == 0)
        {
            if (startupError != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(startupError);
            return;
        }
        await StopExtensionsAsync(token).ConfigureAwait(false);
        foreach (var backup in failed)
        {
            await bundledPluginManager.RestoreAsync(backup, token).ConfigureAwait(false);
            const string warning = "新版启动失败，已恢复之前的版本。";
            if (operation != null) operation.UpdateWarning = warning;
            else RecordUpdate(backup.Id, warning);
        }
        SaveConfiguration();
        await LoadExtensionsAsync(token, true).ConfigureAwait(false);
    }
}
