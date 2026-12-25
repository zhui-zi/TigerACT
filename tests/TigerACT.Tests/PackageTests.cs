using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Dalamud.Plugin.Services;
using TigerACT.ActRuntime;
using TigerACT.Compatibility.Cactbot;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Processes;
using TigerACT.Infrastructure.Storage;
using TigerACT.Infrastructure.Resources;
using TigerACT.Plugin;
using TigerACT.Protocol;

internal static class PackageTests
{
    internal static async Task Run(string root, bool testHost)
    {
        var paths = new PluginPaths(Path.Combine(root, "profile"));
        paths.EnsureCreated();
        var package = TestPaths.Package;
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "TigerACT.json")));
        Check(manifest.RootElement.GetProperty("InternalName").GetString() == "TigerACT" &&
              manifest.RootElement.GetProperty("DalamudApiLevel").GetInt32() == 15 &&
              manifest.RootElement.GetProperty("RepoUrl").GetString() == Plugin.DefaultRepositoryUrl &&
              !string.IsNullOrWhiteSpace(manifest.RootElement.GetProperty("IconUrl").GetString()), "Plugin manifest");
        Check(File.Exists(Path.Combine(package, "LICENSE")), "Missing AGPL-3.0 LICENSE in package");
        var dll = Path.Combine(package, "TigerACT.dll");
        Check(AssemblyName.GetAssemblyName(dll).Version!.ToString() ==
              manifest.RootElement.GetProperty("AssemblyVersion").GetString(), "Plugin version");
        var logger = new PluginLogger(DispatchProxy.Create<IPluginLog, NoOpPluginLogProxy>());
        Check(!Directory.EnumerateFiles(package, "FFXIV_ACT_Plugin*.dll", SearchOption.AllDirectories).Any() &&
              !File.Exists(Path.Combine(package, "Unscrambler.dll")) &&
              !Directory.Exists(Path.Combine(package, "BundledActPlugins")) &&
              !Directory.Exists(Path.Combine(package, "BundledCactbot")), "Runtime-only payload");
        using var downloads = new ResourcePackManager(package, TestPaths.Cache, logger);
        var parser = new ParserResources(downloads);
        await RuntimeDownloadTests.RunAsync(root, logger);
        await parser.EnsureAsync(default);
        await PackagedLoadTests.RunAsync(Path.Combine(root, "dynamic"), parser.DirectoryPath);
        Console.WriteLine("PASS  Parser cache and managed load");
        var assets = new CompatibilityHostAssets(paths.HostDirectory, logger, Path.Combine(package, "host"), package,
            parser.DirectoryPath);
        assets.EnsureExtracted();
        assets.EnsureExtracted();
        foreach (var assembly in CompatibilityHostAssets.SharedPluginAssemblies.Append("TigerACT.Host.exe"))
            Check(File.Exists(Path.Combine(assets.TargetDirectory, assembly)), "Missing Host asset " + assembly);

        var config = new PluginConfiguration();
        config.Normalize();
        var installer = new ActPluginPackageInstaller(paths);
        var bundles = new BundledActPluginManager(installer, config, downloads);
        bundles.LoadBundle();
        ExtensionPlan Resolve() => ExtensionPolicy.Resolve(config, installer, bundles);
        Check(bundles.Plugins.Count == 3, "Extension catalog size");
        Check(Resolve().Installed.Count == 0 && !config.EnableCactbot, "Fresh startup");
        Check(!config.IsActCapabilityAllowed("postnamazu", ActCapability.GameCommand), "Command defaults");
        var sources = Environment.GetEnvironmentVariable("TIGERACT_TEST_EXTENSIONS") ?? Path.Combine(root, "extensions");
        await Parallel.ForEachAsync(bundles.Plugins, async (plugin, token) =>
        {
            var path = await bundles.DownloadAsync(plugin, token);
            var directory = Path.Combine(sources, plugin.Id);
            Directory.CreateDirectory(directory);
            File.Copy(path, Path.Combine(directory, Path.GetFileName(path)), true);
            if (plugin.TranslationUrl.Length > 0)
                File.Copy(Path.Combine(Path.GetDirectoryName(path)!, "zh-CN.triglations.xml"),
                    Path.Combine(directory, "zh-CN.triglations.xml"), true);
            Console.WriteLine("PASS  Verified " + plugin.Id);
        });
        await ExtensionUpdateTests.Run(root, sources, logger);
        foreach (var id in ExtensionPolicy.Order)
            await ExtensionPolicy.SetEnabledAsync(config, bundles, id, true, default);
        var plan = Resolve();
        Check(plan.Installed.Count == 3 && plan.Enabled("simulant"),
            "Installed: " + string.Join(",", plan.Installed.Keys) + " blocked: " + string.Join(",", plan.Blocked));
        Check(plan.Shared.AllowedPluginIds.SequenceEqual(["postnamazu", "triggernometry", "simulant"]),
            "Shared load order: " + string.Join(",", plan.Shared.AllowedPluginIds));
        Check(config.ActPluginPermissions.Count == 0 &&
            config.IsActCapabilityAllowed("triggernometry", ActCapability.TextToSpeech) &&
            !config.IsActCapabilityAllowed("triggernometry", ActCapability.HighRiskScript) &&
            !config.IsActCapabilityAllowed("triggernometry", ActCapability.LaunchExternalProcess), "Capability defaults");
        config.SetActCapability("triggernometry", ActCapability.TextToSpeech, false);
        config.Normalize();
        Check(!config.IsActCapabilityAllowed("triggernometry", ActCapability.TextToSpeech), "Preserve disabled feature");
        config.SetActCapability("triggernometry", ActCapability.TextToSpeech, true);
        Check(config.ActPluginPermissions.Count == 0, "Only persist non-default choices");
        config.DisabledActPluginIds.Add("simulant");
        Check(!Resolve().Enabled("simulant") && Resolve().Enabled("triggernometry"), "Independent disable");
        config.DisabledActPluginIds.Remove("simulant");
        Console.WriteLine("PASS  Packaged Host, three extensions, and capability presets");

        var cactbot = new CactbotPackageInstaller(paths, logger);
        var resources = new BundledCactbotManager(downloads, cactbot);
        Check(await resources.EnsureCurrentAsync(default) && cactbot.IsInstalled &&
              !await resources.EnsureCurrentAsync(default), "Cactbot install and reuse");
        const string socket = "ws://127.0.0.1:10501/ws";
        var page = SelfHostedActRuntime.RaidbossUri(Path.Combine(paths.CactbotDirectory, "raidboss.html"), socket);
        Check(page.IsFile && page.Query.Contains("forceTTS=1&OVERLAY_WS=" + socket, StringComparison.Ordinal),
            "Raidboss must request speech and attach to the ACT event stream");
        Console.WriteLine("PASS  Cactbot " + resources.BundledVersion + " install and reuse");

        var single = new PluginConfiguration();
        single.Normalize();
        var isolated = new ActPluginPackageInstaller(new PluginPaths(Path.Combine(root, "independent")));
        using var offline = new HttpClient(new Offline());
        using var cache = new ResourcePackManager(package, TestPaths.Cache, logger, offline);
        var standalone = new BundledActPluginManager(isolated, single, cache);
        standalone.LoadBundle();
        var sim = standalone.Plugins.Single(p => p.Id == "simulant");
        await ExtensionPolicy.SetEnabledAsync(single, standalone, sim.Id, true, default);
        var first = ExtensionPolicy.Resolve(single, isolated, standalone);
        Check(first.Enabled("simulant") && !first.Installed["simulant"].Manifest.UserInstalled &&
            first.Installed["simulant"].DisplayVersion == "0.5.0.0", "Standalone source");
        Check(first.Shared.AllowedPluginIds.SequenceEqual(["simulant"]), "Standalone authorization");
        await ExtensionPolicy.SetEnabledAsync(single, standalone, sim.Id, false, default);
        Check(!ExtensionPolicy.Resolve(single, isolated, standalone).Enabled("simulant"), "Explicit disable");
        await new ParserResources(cache).EnsureAsync(default);
        foreach (var plugin in standalone.Plugins) await standalone.DownloadAsync(plugin, default);
        Console.WriteLine("PASS  Offline parser and extension reuse, standalone Simulant " + sim.Version);

        using var empty = new ResourcePackManager(package, Path.Combine(root, "empty"), logger, offline);
        var missing = new BundledActPluginManager(isolated, single, empty);
        missing.LoadBundle();
        var stopped = false;
        try
        {
            await ExtensionPolicy.SetEnabledAsync(single, missing, "postnamazu", true, default, () =>
            {
                stopped = true;
                return Task.CompletedTask;
            });
            throw new Exception("Offline installation unexpectedly succeeded.");
        }
        catch (IOException) { }
        Check(!stopped && !single.BundledPluginDisclosureKeys.ContainsKey("postnamazu"), "Failed download modified the active host");
        Console.WriteLine("PASS  Failed downloads leave other extensions intact");

        if (!testHost) return;
        var tests = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var runner = Path.Combine(tests, "TigerACT.HostSmokeTests", "bin", "Release",
            "net10.0-windows", "TigerACT.HostSmokeTests.exe");
        var info = new ProcessStartInfo(runner)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        info.Environment["TIGERACT_TEST_EXTENSIONS"] = sources;
        info.ArgumentList.Add(Path.Combine(assets.TargetDirectory, "TigerACT.Host.exe"));
        info.ArgumentList.Add(paths.ActPluginDirectory);
        info.ArgumentList.Add(Path.Combine(root, "host-test"));
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)); }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        await Task.WhenAll(output, errors);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Packaged Host tests failed ({process.ExitCode}).\n{await output}\n{await errors}");
        Console.WriteLine("PASS  Extracted Host and installed ACT extensions");
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => throw new HttpRequestException("Offline test");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
