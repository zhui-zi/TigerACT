using System.Collections.Concurrent;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Infrastructure.Processes;
using TigerACT.Protocol;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private volatile ExtensionPlan extensions = ExtensionPlan.Empty;
    private volatile string? extensionError;
    private volatile string? bundleError;
    private readonly SemaphoreSlim changes = new(1, 1);
    private readonly ConcurrentDictionary<string, ExtensionOperation> extensionOperations = new();
    private bool htmlOverlaySuppressionApplied;
    private volatile bool cactbotPrepared;

    private bool NeedsOverlay()
    {
        if (!configuration.EmbeddedPlugins.OverlayPluginEnabled) return false;
        var plan = extensions;
        if (cactbotPrepared || plan.Enabled("triggernometry") || plan.Enabled("postnamazu")) return true;
        return configuration.GetOverlayWindowSettingsSnapshot().Any(static pair =>
            (pair.Value.OpenOnStartup || pair.Value.IsVisible) && !SelfHostedActRuntime.IsCactbotOverlayName(pair.Key));
    }

    private IReadOnlyDictionary<string, HtmlOverlayWindowSettings> OverlayWindowsToRestore()
    {
        var windows = configuration.GetOverlayWindowSettingsSnapshot();
        return windows.Where(pair => !SelfHostedActRuntime.IsCactbotOverlayName(pair.Key) ||
            (cactbotPrepared && pair.Key is not (SelfHostedActRuntime.CactbotAlertsOverlayName or
                SelfHostedActRuntime.CactbotTimelineOverlayName))).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private void SyncOverlay()
    {
        if (!actRuntime.IsParserRunning) return;
        if (NeedsOverlay())
        {
            if (!actRuntime.IsOverlayRunning) actRuntime.StartOverlay();
            if (cactbotPrepared && (!actRuntime.RaidbossOpen ||
                !actRuntime.OverlayTemplates.Any(t => t.Name == SelfHostedActRuntime.CactbotOverlayName)))
                actRuntime.StartCactbot();
        }
        else if (actRuntime.IsOverlayRunning)
        {
            actRuntime.StopOverlay();
            htmlOverlaySuppressionApplied = false;
        }
    }

    private int changing;
    private int ready;
    private bool Busy => Volatile.Read(ref ready) == 0 || Volatile.Read(ref changing) != 0 || changes.CurrentCount == 0;

    private HostPermissionSnapshot BuildHostPermissionSnapshot() => extensions.Shared;

    private Task? parserConflictCheck;

    private void CheckActiveParsers()
    {
        long now = Environment.TickCount64;
        if (now < nextConflictCheck || parserConflictCheck is { IsCompleted: false }) return;
        nextConflictCheck = now + 3000;
        // InstalledPlugins takes the plugin manager lock, including during updates.
        parserConflictCheck = StartBackgroundOperation(async () =>
        {
            var conflict = FindConflict();
            shutdown.Token.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref conflictingParser, conflict) == conflict) return;
            await startup.WaitAsync(shutdown.Token).ConfigureAwait(false);
            await changes.WaitAsync(shutdown.Token).ConfigureAwait(false);
            try
            {
                if (!IsSessionActive())
                {
                    await StopExtensionsAsync(shutdown.Token).ConfigureAwait(false);
                    if (LiveUpload)
                        await Uploads.StopLiveAsync().ConfigureAwait(false);
                    await parserEngine.StopAsync(shutdown.Token).ConfigureAwait(false);
                    return;
                }

                await PrepareCactbotAsync(shutdown.Token).ConfigureAwait(false);
                if (configuration.EnableParsing && configuration.AutoStartParser)
                    await parserEngine.StartAsync(shutdown.Token).ConfigureAwait(false);
                await LoadExtensionsAsync(shutdown.Token).ConfigureAwait(false);
            }
            finally { changes.Release(); }
        });
    }

    private void Change(string title, Func<CancellationToken, Task> action)
    {
        if (Busy || Interlocked.Exchange(ref changing, 1) != 0) return;
        StartBackgroundOperation(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            await changes.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await action(timeout.Token).ConfigureAwait(false);
                SaveConfiguration();
                ShowMessage(title);
            }
            catch (OperationCanceledException) when (!shutdown.IsCancellationRequested)
            {
                ShowMessage("操作超时，请检查解析器和扩展状态。", true);
            }
            finally { changes.Release(); }
        }, () => Interlocked.Exchange(ref changing, 0));
    }

    private async Task LoadExtensionsAsync(CancellationToken token, bool manual = false)
    {
        var plan = ExtensionPolicy.Resolve(configuration, packageInstaller, bundledPluginManager);
        extensions = plan;
        if (!IsSessionActive()) return;
        extensionError = null;
        var failures = new List<string>();
        try { SyncOverlay(); }
        catch (Exception ex) { failures.Add("OverlayPlugin · " + ex.GetBaseException().Message); }
        if (plan.Shared.AllowedPluginIds.Count > 0 && hostSupervisor?.IsRunning != true)
        {
            Volatile.Write(ref silverDasherEventsEnabled, plan.Enabled("silverdasher") ? 1 : 0);
            try { await StartHostAsync(hostSupervisor ??= CreateHost(), manual, token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                await StopExtensionsAsync(CancellationToken.None).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                failures.Add("ACT 扩展 · " + ex.GetBaseException().Message);
            }
        }
        if (failures.Count != 0)
        {
            extensionError = string.Join(" / ", failures);
            throw new InvalidOperationException(extensionError);
        }
    }

    private async Task StartHostAsync(ActHostSupervisor host, bool manual, CancellationToken token)
    {
        lock (hostStateLock)
        {
            if (hostZone is { } zone) host.PublishZone(zone.TerritoryId, zone.ZoneName);
            if (hostCombatFinished is { } finished) host.PublishEncounter(finished);
        }
        await parserResources.EnsureAsync(token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        if (manual) await host.StartAsync(timeout.Token).ConfigureAwait(false);
        else if (!await host.StartAutomaticallyAsync(timeout.Token).ConfigureAwait(false))
            throw new InvalidOperationException("扩展已暂停，请手动重启。");
        await host.WaitForPluginStartupAsync(timeout.Token).ConfigureAwait(false);
    }

    private string ExtensionLabel(string id)
        => id == "manual-import"
            ? "第三方插件导入"
            : extensions.Installed.TryGetValue(id, out var item) && !string.IsNullOrWhiteSpace(item.Manifest.Name)
                ? item.Manifest.Name
                : ExtensionPolicy.Label(id);

    private void ApplyExtension(string id, bool enabled)
        => UpdateExtension(id, enabled ? "已启用" : "已停用",
            (token, stop, operation) => ExtensionPolicy.SetEnabledAsync(configuration, bundledPluginManager, id,
                enabled, token, stop, operation));

    private void ImportManualExtension(string packagePath)
    {
        var importedName = Path.GetFileNameWithoutExtension(packagePath);
        RunExtensionOperationCore("manual-import", () => $"{importedName} 已导入并启用", async (token, beginApply, operation) =>
        {
            var stopped = false;
            async Task StopAsync()
            {
                await beginApply().ConfigureAwait(false);
                extensionError = null;
                operation.Set("导入中");
                stopped = true;
                await StopExtensionsAsync(token).ConfigureAwait(false);
            }
            try
            {
                var installed = await ExtensionPolicy.ImportManualAsync(
                    configuration, packageInstaller, packagePath, token, StopAsync).ConfigureAwait(false);
                importedName = installed.Manifest.Name;
                SaveConfiguration();
            }
            finally
            {
                if (stopped && !shutdown.IsCancellationRequested)
                {
                    operation.Set("启动中");
                    await LoadExtensionsAsync(shutdown.Token, manual: true).ConfigureAwait(false);
                }
            }
        });
    }

    private void ApplyManualExtension(string id, bool enabled)
        => UpdateExtension(id, enabled ? "已启用" : "已停用",
            async (_, stop, _) =>
            {
                await ExtensionPolicy.SetManualEnabledAsync(configuration, id, enabled, stop).ConfigureAwait(false);
                return null;
            });

    private void UninstallManualExtension(string id)
        => UpdateExtension(id, "已卸载",
            async (token, stop, _) =>
            {
                await ExtensionPolicy.UninstallManualAsync(configuration, packageInstaller, id, token, stop)
                    .ConfigureAwait(false);
                return null;
            });

    private ExtensionStatus? GetExtensionStatus(string id) =>
        extensionOperations.TryGetValue(id, out var operation) ? operation.Status : null;

    private bool BeginExtensionOperation(string id, ExtensionOperation operation)
        => extensionOperations.TryAdd(id, operation) ||
           (extensionOperations.TryGetValue(id, out var previous) && previous.Status.Error != null &&
            extensionOperations.TryUpdate(id, operation, previous));

    private void RunExtensionOperation(string id, string message,
        Func<CancellationToken, Func<Task>, ExtensionOperation, Task> update)
        => RunExtensionOperationCore(id, () => message, update);

    private void RunExtensionOperationCore(string id, Func<string> message,
        Func<CancellationToken, Func<Task>, ExtensionOperation, Task> update)
    {
        var operation = new ExtensionOperation();
        if (!BeginExtensionOperation(id, operation)) return;

        var task = StartBackgroundOperation(async () =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var token = timeout.Token;
            var applying = false;
            async Task BeginApply()
            {
                // Downloads are independent. Only installation, configuration and host changes share a lock.
                operation.Set("等待中");
                await startup.WaitAsync(token).ConfigureAwait(false);
                await changes.WaitAsync(token).ConfigureAwait(false);
                applying = true;
                operation.Set("应用中");
            }
            try
            {
                await update(token, BeginApply, operation).ConfigureAwait(false);
                SaveConfiguration();
                RecordUpdate(id, operation.UpdateWarning);
                ShowMessage(message());
                extensionOperations.TryRemove(id, out _);
            }
            catch (Exception ex) when (!shutdown.IsCancellationRequested)
            {
                logger.Error(ex, $"Extension change failed for {id}.");
                var error = ex is OperationCanceledException ? "操作超时，请重试。" : ex.Message;
                operation.Status = new("失败", Error: error);
                ShowMessage($"{ExtensionLabel(id)} · {error}", true);
            }
            finally
            {
                if (applying) changes.Release();
            }
        });
        if (task is null) extensionOperations.TryRemove(id, out _);
    }

    private void UpdateExtension(string id, string action,
        Func<CancellationToken, Func<Task>, ExtensionOperation, Task<ExtensionBackup?>> update)
    {
        RunExtensionOperation(id, $"{ExtensionLabel(id)} {action}", async (token, beginApply, operation) =>
        {
            var stopped = false;
            ExtensionBackup? backup = null;
            async Task StopAsync()
            {
                await beginApply().ConfigureAwait(false);
                extensionError = null;
                operation.Set("切换中");
                stopped = true;
                await StopExtensionsAsync(token).ConfigureAwait(false);
            }
            try
            {
                backup = await update(token, StopAsync, operation).ConfigureAwait(false);
                SaveConfiguration();
            }
            finally
            {
                if (stopped && !shutdown.IsCancellationRequested)
                {
                    operation.Set("启动中");
                    await StartUpdatedExtensionsAsync(backup == null ? [] : [backup], shutdown.Token, operation)
                        .ConfigureAwait(false);
                }
            }
        });
    }

    private void OpenExtension(string id)
    {
        var supervisor = hostSupervisor;
        if (supervisor?.IsRunning != true || !supervisor.OpenPluginUi(id))
            ShowMessage("扩展尚未就绪，请检查运行状态。", true);
    }

    private void PrepareCactbotWindows()
    {
        configuration.RegisterOverlayWindow(SelfHostedActRuntime.CactbotOverlayName).OpenOnStartup = true;
        configuration.EmbeddedPlugins.OverlayPluginEnabled = true;
        cactbotPrepared = true;
    }

    private void EnableCactbot(bool enabled)
    {
        RunExtensionOperation("cactbot", enabled ? "Cactbot 已启用" : "Cactbot 已关闭", async (token, beginApply, operation) =>
        {
            if (enabled) await bundledCactbot.EnsureCurrentAsync(token, operation).ConfigureAwait(false);
            await beginApply().ConfigureAwait(false);
            if (!enabled)
            {
                configuration.EnableCactbot = false;
                cactbotPrepared = false;
                EndRaidbossEditing();
                await actRuntime.StopCactbotAsync().WaitAsync(token).ConfigureAwait(false);
                SyncOverlay();
                return;
            }
            operation.Set("启动中");
            if (actRuntime.RaidbossHost is { Status: OffscreenOverlayStatus.Error })
                await actRuntime.StopCactbotAsync().WaitAsync(token).ConfigureAwait(false);
            var firstOpen = !configuration.GetOverlayWindowSettings(SelfHostedActRuntime.CactbotOverlayName).HasBeenOpened;
            PrepareCactbotWindows();
            try
            {
                SyncOverlay();
                configuration.EnableCactbot = true;
                if (firstOpen && !configuration.CactbotVoiceOnly) EditRaidbossLayout();
            }
            catch
            {
                cactbotPrepared = false;
                await actRuntime.StopCactbotAsync().ConfigureAwait(false);
                SyncOverlay();
                throw;
            }
        });
    }
}
