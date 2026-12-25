using System.Diagnostics;

internal sealed class TestProcess(string root, string extensions)
{
    internal async Task RunAsync(string project, params string[] args)
    {
        var name = "TigerACT." + project;
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var tests = output.Parent!.Parent!.Parent!.Parent!;
        var file = Path.Combine(tests.FullName, name, "bin", output.Parent.Name, output.Name, name + ".exe");
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (project == "HostSmokeTests")
            info.StandardOutputEncoding = info.StandardErrorEncoding = System.Text.Encoding.UTF8;
        info.Environment["TIGERACT_TEST_ROOT"] = root;
        info.Environment["TIGERACT_TEST_EXTENSIONS"] = extensions;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {name}.");
        var outputTask = ForwardAsync(process.StandardOutput, Console.Out);
        var errorTask = ForwardAsync(process.StandardError, Console.Error);
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)); }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            throw new TimeoutException($"{name} exceeded five minutes.");
        }
        finally
        {
            await Task.WhenAll(outputTask, errorTask).WaitAsync(TimeSpan.FromSeconds(10));
        }
        if (process.ExitCode != 0) throw new InvalidOperationException($"{name} exited with code {process.ExitCode}.");
    }

    private static async Task ForwardAsync(StreamReader source, TextWriter destination)
    {
        while (await source.ReadLineAsync() is { } line)
            await destination.WriteLineAsync(line);
    }
}
