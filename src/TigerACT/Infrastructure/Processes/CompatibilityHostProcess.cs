using System.Diagnostics;
using TigerACT.Infrastructure.Logging;

namespace TigerACT.Infrastructure.Processes;

public sealed class CompatibilityHostProcess : IAsyncDisposable
{
    private static readonly TimeSpan GracefulExitWindow = TimeSpan.FromSeconds(12);
    private CancellationTokenSource? lifetime;
    private IDisposable? job;
    private readonly PluginLogger logger;
    private Process? process;

    public CompatibilityHostProcess(PluginLogger logger)
    {
        this.logger = logger;
    }

    public bool IsRunning => process is { HasExited: false };
    internal int ProcessId => process is { HasExited: false } running
        ? running.Id : throw new InvalidOperationException("The ACT Host process is not running.");

    public Task StartAsync(HostLaunchSpec launchSpec, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsRunning)
        {
            return Task.CompletedTask;
        }

        if (launchSpec.RequiresExistingExecutable && !File.Exists(launchSpec.FileName))
        {
            throw new FileNotFoundException("Compatibility host executable was not found.", launchSpec.FileName);
        }

        ReleaseProcess();
        var startInfo = new ProcessStartInfo(launchSpec.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = launchSpec.WorkingDirectory,
        };
        foreach (var argument in launchSpec.PrefixArguments.Concat(arguments))
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add("--parent");
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
        startInfo.ArgumentList.Add("--parent-stdin");
        process = Process.Start(startInfo) ?? throw new InvalidOperationException("Compatibility host process did not start.");
        job = HostJob.Attach(process);
        lifetime = new();
        _ = DrainAsync(process.StandardOutput, false, lifetime.Token);
        _ = DrainAsync(process.StandardError, true, lifetime.Token);
        logger.Information("Compatibility host process started.");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var current = process;
        if (current is null)
        {
            return;
        }

        try
        {
            if (!current.HasExited)
            {
                try
                {
                    await current.WaitForExitAsync(cancellationToken)
                        .WaitAsync(GracefulExitWindow, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    logger.Warning(
                        "Compatibility Host did not exit after the twelve-second graceful shutdown window; terminating it.");
                }
                catch (OperationCanceledException)
                {
                    if (!current.HasExited)
                    {
                        Terminate(current);
                        await current.WaitForExitAsync(CancellationToken.None)
                            .WaitAsync(TimeSpan.FromSeconds(1))
                            .ConfigureAwait(false);
                    }

                    throw;
                }

                if (!current.HasExited)
                {
                    Terminate(current);
                    await current.WaitForExitAsync(CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(1))
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // A cancellation can kill the child and rethrow. Release the exited
            // process handle in that path too, without losing a still-live child.
            if (current.HasExited)
            {
                ReleaseProcess();
                logger.Information("Compatibility host process stopped.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void ReleaseProcess()
    {
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        process?.Dispose();
        process = null;
        job?.Dispose();
        job = null;
    }

    private void Terminate(Process child)
    {
        try { child.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.Warning($"Host termination failed: {ex.Message}");
            job?.Dispose();
        }
    }
    private async Task DrainAsync(StreamReader reader, bool error, CancellationToken token)
    {
        try
        {
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (error) logger.Warning($"host error: {line}");
                else logger.Information($"host: {line}");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
        {
            if (!token.IsCancellationRequested)
                logger.Warning($"Host {(error ? "error" : "output")} drain stopped: {ex.Message}");
        }
    }
}

public sealed record HostLaunchSpec(
    string FileName,
    string WorkingDirectory,
    IReadOnlyList<string> PrefixArguments,
    bool RequiresExistingExecutable)
{
    public static HostLaunchSpec ForExecutable(string executablePath)
        => new(
            executablePath,
            Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
            Array.Empty<string>(),
            true);
}
