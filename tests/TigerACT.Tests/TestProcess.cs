using System.Diagnostics;
using System.Xml.Linq;

internal sealed class TestProcess(string root, string extensions)
{
    internal async Task RunUnitAsync(string[] unitGroups, IReadOnlySet<string> selected)
    {
        var report = Path.Combine(root, "unit.xml");
        var arguments = new List<string> { "-noLogo", "-noColor", "-failSkips", "-xml", report };
        var all = selected.Contains("unit");
        var expected = all ? unitGroups : unitGroups.Where(selected.Contains).ToArray();
        if (!all)
            foreach (var group in expected)
                arguments.AddRange(["-trait", $"Group={group}"]);

        await RunAsync("UnitTests", arguments.ToArray());

        // The xUnit console returns success for an empty filter.
        var tests = XDocument.Load(report).Descendants("test").ToArray();
        if (tests.Length == 0 || tests.Any(test => (string?)test.Attribute("result") != "Pass"))
            throw new InvalidOperationException("Expected a nonempty, passing xUnit run.");
        var actual = tests.Descendants("trait")
            .Where(t => (string?)t.Attribute("name") == "Group")
            .Select(t => (string?)t.Attribute("value"));
        var missing = expected.Except(actual, StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length != 0)
            throw new InvalidOperationException("No xUnit cases ran for: " + string.Join(", ", missing));
    }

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
