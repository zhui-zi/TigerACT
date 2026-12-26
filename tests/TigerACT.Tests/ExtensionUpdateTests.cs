using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dalamud.Plugin.Services;
using TigerACT.Compatibility.Cactbot;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Processes;
using TigerACT.Infrastructure.Resources;
using TigerACT.Infrastructure.Storage;
using TigerACT.Plugin;

internal static class ExtensionUpdateTests
{
    private sealed class PublicationServer : HttpMessageHandler
    {
        internal readonly Dictionary<string, byte[]> Files = [];
        internal bool Offline;
        internal int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Requests);
            if (Offline) throw new HttpRequestException("Offline");
            if (!Files.TryGetValue(request.RequestUri!.AbsoluteUri, out var data))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }

        internal void Publish(string repo, string tag, string file, byte[] bytes, string? url = null)
        {
            var source = $"https://github.com/{repo}/releases/download/{tag}/{file}";
            Files[source] = bytes;
            Files[$"https://api.github.com/repos/{repo}/releases/latest"] = JsonSerializer.SerializeToUtf8Bytes(new
            {
                tag_name = tag, draft = false, prerelease = false,
                assets = new[] { new { name = file, size = bytes.Length, digest = "sha256:" + Hash(bytes),
                    browser_download_url = url ?? source } },
            });
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static async Task Run(string root, string files, PluginLogger logger, ParserResources parser)
    {
        var paths = new PluginPaths(Path.Combine(root, "updater"));
        var server = new PublicationServer();
        using var http = new HttpClient(server);
        using var downloads = new ResourcePackManager(TestPaths.Package, paths.ResourcePackCacheDirectory, logger, http);
        var installer = new ActPluginPackageInstaller(paths);
        var config = new PluginConfiguration();
        BundledActPluginManager OpenCatalog()
        {
            var result = new BundledActPluginManager(installer, config, downloads);
            result.LoadBundle();
            return result;
        }
        var catalog = OpenCatalog();
        var post = catalog.Plugins.Single(p => p.Id == "postnamazu");
        var dll = File.ReadAllBytes(Path.Combine(files, "postnamazu", "PostNamazu.dll"));
        const string publisher = "Natsukage/PostNamazu";
        const string cdn = ResourcePackManager.ChineseChannel;
        server.Files[cdn + "PostNamazu.dll"] = dll;
        server.Publish(publisher, "1.3.6.6", "PostNamazu.zip", [1]);
        post.Version = "1.3.6.6";
        post.Sha256 = new string('0', 64);
        await catalog.InstallAsync(post, default, operation: new(), automatic: true);
        if (server.Requests != 0) throw new Exception("An absent extension was fetched at startup");
        await ExtensionPolicy.SetEnabledAsync(config, catalog, post.Id, true, default, operation: new());
        InstalledActPlugin Installed(string id) => installer.Discover(config.DisabledActPluginIds).Single(p => p.Manifest.Id == id);
        if (!catalog.IsAllowedToLoad(Installed(post.Id)) || Installed(post.Id).DisplayVersion != "1.3.6.7")
            throw new Exception("Chinese maintainer release did not override stale stable version");
        var approval = config.BundledPluginDisclosureKeys[post.Id];
        var updated = OpenCatalog();
        server.Offline = true;
        var offline = new ExtensionOperation();
        await updated.InstallAsync(updated.Plugins.Single(p => p.Id == post.Id), default, operation: offline, automatic: true);
        if (offline.UpdateWarning == null || !updated.IsAllowedToLoad(Installed(post.Id)) ||
            config.BundledPluginDisclosureKeys[post.Id] != approval)
            throw new Exception("Lost installed release or approval during offline startup");
        server.Offline = false;
        var before = server.Requests;
        config.DisabledActPluginIds.Add(post.Id);
        await catalog.InstallAsync(post, default, operation: new(), automatic: true);
        if (server.Requests != before || Installed(post.Id).Enabled) throw new Exception("Disabled extension updated");
        config.DisabledActPluginIds.Clear();
        server.Files[cdn + "PostNamazu.dll"] = [0, 1, 2, 3];
        await catalog.InstallAsync(post, default, operation: new(), automatic: true);
        if (!catalog.IsAllowedToLoad(Installed(post.Id))) throw new Exception("Corrupt publisher response replaced the working DLL");
        server.Publish(publisher, "1.3.7.0", "PostNamazu.zip", [1], "https://example.invalid/unexpected.zip");
        try
        {
            await downloads.GitHubReleaseAsync(publisher, default);
            throw new Exception("Unrelated release URL accepted");
        }
        catch (InvalidDataException) { }
        var zipData = new MemoryStream();
        using (var zip = new ZipArchive(zipData, ZipArchiveMode.Create, true))
        {
            using var stream = zip.CreateEntry("PostNamazu.dll").Open();
            stream.Write(dll);
        }
        server.Publish(publisher, "1.3.6.7", "PostNamazu.zip", zipData.ToArray());
        var extracted = await downloads.FindReleaseAsync(post, new Version(1, 3, 6, 6), new(), default);
        if (extracted?.Plugin.Sha256 != Hash(dll)) throw new Exception("Official fallback extraction failed");
        var entry = Path.Combine(Installed(post.Id).InstallDirectory, "PostNamazu.dll");
        using (var stream = File.Open(entry, FileMode.Append)) stream.WriteByte(1);
        if (catalog.IsAllowedToLoad(Installed(post.Id))) throw new Exception("Unverified local extension change accepted");
        File.WriteAllBytes(entry, dll);
        Console.WriteLine("PASS  Maintainer and official releases, link validation, offline persistence, tampering and disabled extensions");

        var tn = catalog.Plugins.Single(p => p.Id == "triggernometry");
        var library = File.ReadAllBytes(Path.Combine(files, tn.Id, "Triggernometry.dll"));
        var translation = File.ReadAllBytes(Path.Combine(files, tn.Id, "zh-CN.triglations.xml"));
        server.Files[tn.DownloadUrl] = library;
        server.Files[tn.TranslationUrl] = translation;
        server.Files[cdn + "UpdateManifest.xml"] = Encoding.UTF8.GetBytes($"<UpdateManifest Version=\"{tn.Version}\" />");
        await catalog.InstallAsync(tn, default, operation: new());
        var oldKey = config.BundledPluginDisclosureKeys[tn.Id];
        var translationUpdate = Encoding.UTF8.GetBytes("<Language LanguageName=\"中文\"/>");
        server.Files[tn.TranslationUrl] = translationUpdate;
        var change = await catalog.InstallAsync(tn, default, operation: new(), automatic: true);
        var localized = Path.Combine(Installed(tn.Id).InstallDirectory, "zh-CN.triglations.xml");
        if (change == null || !File.ReadAllBytes(localized).SequenceEqual(translationUpdate) || !catalog.IsAllowedToLoad(Installed(tn.Id)))
            throw new Exception("Translation refresh failed");
        config.BundledPluginDisclosureKeys[tn.Id] = await VerifyAutomaticRecoveryAsync(
            paths, parser, change, config.BundledPluginDisclosureKeys[tn.Id], localized);
        if (!File.ReadAllBytes(localized).SequenceEqual(translation) || !catalog.IsAllowedToLoad(Installed(tn.Id)) ||
            config.BundledPluginDisclosureKeys[tn.Id] != oldKey) throw new Exception("Release rollback failed");
        Console.WriteLine("PASS  Translation update, automatic rollback, original approval and Host restart");

        var sim = catalog.Plugins.Single(p => p.Id == "simulant");
        server.Publish("MnFeN/Simulant", "v99.0.0.0", "Simulant.dll", [1]);
        var unsupported = new ExtensionOperation();
        if (await downloads.FindReleaseAsync(sim, new Version(sim.Version), unsupported, default) != null ||
            unsupported.UpdateWarning == null) throw new Exception("Unsupported Simulant release selected");
        Console.WriteLine("PASS  Unsupported host versions preserve current extensions");

        server.Publish("OverlayPlugin/cactbot", "v0.40.1", "cactbot-0.40.1.zip", [1, 2, 3]);
        var release = await downloads.GitHubReleaseAsync("OverlayPlugin/cactbot", default);
        if (release.Version != new Version(0, 40, 1, 0) || release.Size != 3 || release.Sha256 != Hash([1, 2, 3]))
            throw new Exception("Cactbot release metadata failed");
        var cactbot = new CactbotPackageInstaller(paths, logger);
        using var cache = new ResourcePackManager(TestPaths.Package, TestPaths.Cache, logger);
        await new BundledCactbotManager(cache, cactbot).EnsureCurrentAsync(default);
        var initial = cactbot.InstalledVersion;
        var refresh = new BundledCactbotManager(downloads, cactbot);
        var damaged = new ExtensionOperation();
        if (await refresh.EnsureCurrentAsync(default, damaged) || damaged.UpdateWarning == null ||
            !cactbot.IsInstalled || cactbot.InstalledVersion != initial)
            throw new Exception("Damaged Cactbot release replaced live files");
        server.Publish("OverlayPlugin/cactbot", "v0.1.0", "cactbot-0.1.0.zip", [1]);
        var old = new ExtensionOperation();
        if (await refresh.EnsureCurrentAsync(default, old) || old.UpdateWarning != null || cactbot.InstalledVersion != initial)
            throw new Exception("Older Cactbot release was downloaded");
        Console.WriteLine("PASS  Invalid Cactbot ZIP and older releases leave Raidboss intact");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await catalog.InstallAsync(post, cancelled.Token, operation: new(), automatic: true);
            throw new Exception("Cancellation ignored");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<string> VerifyAutomaticRecoveryAsync(PluginPaths paths, ParserResources parser,
        ExtensionBackup backup, string approval, string localized)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var profile = new PluginConfiguration { EnableParsing = false, AutoStartParser = false };
        var services = new UiFixtureServices(new DirectoryInfo(paths.ConfigDirectory), profile);
        var constructor = typeof(Plugin).GetConstructors().Single();
        using var plugin = (Plugin)constructor.Invoke(constructor.GetParameters()
            .Select(p => services.Get(p.ParameterType)).ToArray());
        FieldInfo Field(string name) => typeof(Plugin).GetField(name, fields)!;
        await ((Task)Field("startup").GetValue(plugin)!).WaitAsync(TimeSpan.FromSeconds(10));
        Field("parserResources").SetValue(plugin, parser);
        profile.BundledPluginDisclosureKeys[backup.Id] = approval;
        File.Delete(localized);
        var operation = new ExtensionOperation();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var start = typeof(Plugin).GetMethod("StartUpdatedExtensionsAsync", fields)!;
        await (Task)start.Invoke(plugin, [new[] { backup }, timeout.Token, operation])!;
        var host = (ActHostSupervisor?)Field("hostSupervisor").GetValue(plugin);
        if (host?.Snapshot.StartupStage(backup.Id)?.State != "success" || operation.UpdateWarning == null)
            throw new Exception("Extension did not restart after automatic rollback");
        return profile.BundledPluginDisclosureKeys[backup.Id];
    }
}
