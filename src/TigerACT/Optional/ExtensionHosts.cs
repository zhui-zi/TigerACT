using System.Threading.Channels;
using TigerACT.Infrastructure.Ipc;
using TigerACT.Infrastructure.Processes;

namespace TigerACT.Plugin;

public sealed partial class Plugin
{
    private volatile ActHostSupervisor? hostSupervisor;
    private volatile Channel<HostCommandInvocation>? hostCommands;
    private CancellationTokenSource? hostCommandCancellation;
    private Task? hostCommandWorker;

    private ActHostSupervisor CreateHost()
    {
        var ipc = new HostIpcClient(logger,
            BuildHostPermissionSnapshot, GetHostGameContext, ResolveActiveCombatLogDirectory);
        var host = new ActHostSupervisor(
            paths.HostDirectory, paths.ActPluginDirectory, paths.ConfigDirectory, ipc, logger,
            silverDasherEventsEnabled: extensions.Enabled("silverdasher")
                ? () => Volatile.Read(ref silverDasherEventsEnabled) == 1 : null,
            enableMemoryProtection: true,
            packagedHostDirectory: Path.Combine(pluginAssemblyDirectory, "host"),
            pluginDirectoryProvider: () => paths.ActPluginDirectory,
            entityEpochClock: hostEntityEpochClock,
            sharedAssemblyDirectory: pluginAssemblyDirectory,
            parserAssemblyDirectory: parserResources.DirectoryPath);
        var queue = Channel.CreateBounded<HostCommandInvocation>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
        hostCommands = queue;
        hostCommandCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        hostCommandWorker = RunHostCommandBrokerAsync(queue.Reader, hostCommandCancellation.Token);
        host.CommandRequested += OnHostCommandRequested;
        host.PostNamazuHeadingRequested += OnPostNamazuHeadingRequested;
        host.SilverDasherNotificationRequested += OnSilverDasherNotificationRequested;
        host.GenericTtsRequested += OnHostGenericTtsRequested;
        host.MemoryProtectionChanged += OnHostMemoryProtectionChanged;
        return host;
    }

    private void ReleaseHostOverlays()
    {
        try { Interlocked.Exchange(ref pictoActOverlay, null)?.Dispose(); }
        catch (Exception ex) { logger.Error(ex, "PictoACT overlay cleanup failed."); }
        try { Interlocked.Exchange(ref triggernometryNativeBridge, null)?.Dispose(); }
        catch (Exception ex) { logger.Error(ex, "Native bridge cleanup failed."); }
    }

    private async Task StopExtensionsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (hostSupervisor is { } shared)
            {
                Volatile.Write(ref silverDasherEventsEnabled, 0);
                shared.CommandRequested -= OnHostCommandRequested;
                shared.PostNamazuHeadingRequested -= OnPostNamazuHeadingRequested;
                shared.SilverDasherNotificationRequested -= OnSilverDasherNotificationRequested;
                shared.GenericTtsRequested -= OnHostGenericTtsRequested;
                shared.MemoryProtectionChanged -= OnHostMemoryProtectionChanged;
                hostCommands?.Writer.TryComplete();
                hostCommands = null;
                if (hostCommandCancellation != null)
                {
                    await hostCommandCancellation.CancelAsync().ConfigureAwait(false);
                    if (hostCommandWorker != null) await hostCommandWorker.ConfigureAwait(false);
                    hostCommandCancellation.Dispose();
                    hostCommandCancellation = null;
                    hostCommandWorker = null;
                }
                hostSupervisor = null;
                Interlocked.Exchange(ref pendingPostNamazuHeading, null);
                await shared.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (pictoActOverlay != null || triggernometryNativeBridge != null)
            {
                // DetachDalamudResources also releases both on the framework thread during unload.
                var release = services.Framework.RunOnFrameworkThread(ReleaseHostOverlays);
                try { await release.WaitAsync(shutdown.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            }
        }
    }
}
