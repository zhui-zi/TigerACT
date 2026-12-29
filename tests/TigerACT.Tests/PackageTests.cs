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
    internal static async Task<string[]> Run(string root, string sources)
    {
        var paths = new PluginPaths(Path.Combine(root, "profile"));
        paths.EnsureCreated();
        var package = TestPaths.Package;
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(package, "TigerACT.json")));
        Check(manifest.RootElement.GetProperty("InternalName").GetString() == "TigerACT" &&
              manifest.RootElement.GetProperty("DalamudApiLevel").GetInt32() == 15 &&
              manifest.RootElement.GetProperty("RepoUrl").GetString() == Plugin.DefaultRepositoryUrl &&
              !string.IsNullOrWhiteSpace(manifest.RootElement.GetProperty("IconUrl").GetString()), "Plugin manifest");
        CheckLicenses(package);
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
        await parser.EnsureAsync(default);
        await PackagedLoadTests.RunAsync(Path.Combine(root, "dynamic"), parser.DirectoryPath);
        Console.WriteLine("PASS  Parser cache and managed load");
        var assets = new CompatibilityHostAssets(paths.HostDirectory, logger, Path.Combine(package, "host"), package,
            parser.DirectoryPath);
        assets.EnsureExtracted();
        assets.EnsureExtracted();
        foreach (var assembly in CompatibilityHostAssets.SharedPluginAssemblies.Append(CompatibilityHostAssets.ExecutableName))
            Check(File.Exists(Path.Combine(assets.TargetDirectory, assembly)), "Missing Host asset " + assembly);

        var config = new PluginConfiguration();
        config.Normalize();
        var installer = new ActPluginPackageInstaller(paths);
        var bundles = new BundledActPluginManager(installer, config, downloads);
        bundles.LoadBundle();
        ExtensionPlan Resolve() => ExtensionPolicy.Resolve(config, installer, bundles);
        Check(bundles.Plugins.Count == ExtensionPolicy.Order.Length, "Extension catalog size");
        Check(Resolve().Installed.Count == 0 && !config.EnableCactbot, "Fresh startup");
        Check(!config.IsActCapabilityAllowed("postnamazu", ActCapability.GameCommand), "Command defaults");
        await Parallel.ForEachAsync(bundles.Plugins, async (plugin, token) =>
        {
            if (plugin.Id == "silverdasher") return;
            var path = await bundles.DownloadAsync(plugin, token);
            var directory = Path.Combine(sources, plugin.Id);
            Directory.CreateDirectory(directory);
            File.Copy(path, Path.Combine(directory, Path.GetFileName(path)), true);
            if (plugin.TranslationUrl.Length > 0)
                File.Copy(Path.Combine(Path.GetDirectoryName(path)!, "zh-CN.triglations.xml"),
                    Path.Combine(directory, "zh-CN.triglations.xml"), true);
            Console.WriteLine("PASS  Verified " + plugin.Id);
        });
        await ExtensionUpdateTests.Run(root, sources, logger, parser);
        foreach (var id in ExtensionPolicy.Order)
            await ExtensionPolicy.SetEnabledAsync(config, bundles, id, true, default);
        var plan = Resolve();
        Check(plan.Installed.Count == ExtensionPolicy.Order.Length && plan.Enabled("simulant"),
            "Installed: " + string.Join(",", plan.Installed.Keys) + " blocked: " + string.Join(",", plan.Blocked));
        Check(plan.Shared.AllowedPluginIds.SequenceEqual(ExtensionPolicy.Order),
            "Shared load order: " + string.Join(",", plan.Shared.AllowedPluginIds));
        if (ResourcePackManager.HasSilverDasherChannel)
        {
            var silver = plan.Installed["silverdasher"];
            var descriptor = bundles.Plugins.Single(p => p.Id == "silverdasher");
            try
            {
                ResourcePackManager.VerifySilverRelease(descriptor, "{}"u8.ToArray(), new byte[64]);
                throw new Exception("Unsigned SilverDasher release accepted.");
            }
            catch (InvalidDataException) { }
            Check(!silver.Manifest.UserInstalled && plan.Enabled("silverdasher") &&
                config.IsActCapabilityAllowed("silverdasher", ActCapability.NativeGameMemory) &&
                File.Exists(Path.Combine(silver.InstallDirectory, "data", "opcodes.json")) &&
                silver.DisplayVersion == FileVersionInfo.GetVersionInfo(
                    Path.Combine(silver.InstallDirectory, "libs", "SilverDasher.Core.dll")).FileVersion,
                "SilverDasher installation and Core version");
            await ExtensionPolicy.SetEnabledAsync(config, bundles, "silverdasher", false, default);
            Check(!Resolve().Enabled("silverdasher"), "Disable SilverDasher");
            await ExtensionPolicy.SetEnabledAsync(config, bundles, "silverdasher", true, default);
            Check(Resolve().Enabled("silverdasher"), "Reactivate SilverDasher");
            var dependency = Path.Combine(silver.InstallDirectory, "libs", "MQTTnet.dll");
            var original = File.ReadAllBytes(dependency);
            try
            {
                File.WriteAllBytes(dependency, [0]);
                Check(!Resolve().Enabled("silverdasher"), "Reject modified SilverDasher dependency");
            }
            finally { File.WriteAllBytes(dependency, original); }
            Console.WriteLine("PASS  SilverDasher " + silver.DisplayVersion + " installation, integrity and reactivation");
        }
        Check(config.ActPluginPermissions.Count == 0 &&
            config.IsActCapabilityAllowed("triggernometry", ActCapability.TextToSpeech) &&
            !config.IsActCapabilityAllowed("triggernometry", ActCapability.HighRiskScript) &&
            !config.IsActCapabilityAllowed("triggernometry", ActCapability.LaunchExternalProcess), "Capability defaults");
        config.DisabledActPluginIds.Add("simulant");
        Check(!Resolve().Enabled("simulant") && Resolve().Enabled("triggernometry"), "Independent disable");
        config.DisabledActPluginIds.Remove("simulant");
        Console.WriteLine("PASS  Packaged Host, managed extensions, and capability presets");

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
        foreach (var plugin in standalone.Plugins.Where(p => p.Id != "silverdasher"))
            await standalone.DownloadAsync(plugin, default);
        if (ResourcePackManager.HasSilverDasherChannel)
        {
            var offlineBundles = new BundledActPluginManager(installer, config, cache);
            offlineBundles.LoadBundle();
            await offlineBundles.InstallAsync(offlineBundles.Plugins.Single(p => p.Id == "silverdasher"),
                default, operation: new(), automatic: true);
            Check(Resolve().Enabled("silverdasher"), "SilverDasher must remain usable offline");
        }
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

        return [Path.Combine(assets.TargetDirectory, CompatibilityHostAssets.ExecutableName),
            paths.ActPluginDirectory, Path.Combine(root, "host-test")];
    }

    private static void CheckLicenses(string package)
    {
        var license = File.ReadAllText(Path.Combine(package, "LICENSE"));
        Check(license.StartsWith("MIT License", StringComparison.Ordinal) &&
              license.Contains("zhui-zi and TigerACT contributors", StringComparison.Ordinal) &&
              license.Contains("Permission is hereby granted", StringComparison.Ordinal) &&
              license.Contains("THE SOFTWARE IS PROVIDED \"AS IS\"", StringComparison.Ordinal),
            "Missing TigerACT MIT license");
        var notice = File.ReadAllText(Path.Combine(package, "NOTICE.md"));
        Check(notice.Contains("TigerACT", StringComparison.Ordinal) &&
              notice.Contains("DalamudActCompat contributors", StringComparison.Ordinal) &&
              notice.Contains("GNU GPL v3", StringComparison.Ordinal), "Missing TigerACT or DACT notice");

        var vendor = Path.Combine(package, "vendor", "IINACT");
        foreach (var file in new[] { "LICENSE", "machina/LICENSE.md" })
        {
            var gpl = File.ReadAllText(Path.Combine(vendor, file));
            Check(gpl.TrimStart().StartsWith("GNU GENERAL PUBLIC LICENSE", StringComparison.Ordinal) &&
                  gpl.Contains("Version 3, 29 June 2007", StringComparison.Ordinal), "Missing GPL v3 in " + file);
        }
        string[] overlays = ["OverlayPlugin.Common/LICENSE.txt", "OverlayPlugin.Core/LICENSE.txt",
            "OverlayPlugin.Core/resources/act-overlays/LICENSE"];
        foreach (var file in overlays)
            Check(File.ReadAllText(Path.Combine(vendor, file)).Contains("Permission is hereby granted", StringComparison.Ordinal),
                "Missing MIT notice in " + file);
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
