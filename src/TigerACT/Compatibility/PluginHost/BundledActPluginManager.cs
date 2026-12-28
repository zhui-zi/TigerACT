using System.Security.Cryptography;
using System.Text;
using TigerACT.Infrastructure.Resources;
using TigerACT.Plugin;

namespace TigerACT.Compatibility.PluginHost;

internal sealed record ExtensionBackup(string Id, string Directory, string Approval);

public sealed class BundledActPluginManager(
    ActPluginPackageInstaller installer,
    PluginConfiguration configuration,
    ResourcePackManager downloads)
{
    public IReadOnlyList<BundledActPluginDescriptor> Plugins { get; private set; } = [];

    public void LoadBundle()
    {
        var manifest = ResourcePackManager.ReadLock("bundled-plugins.lock.json", RuntimeManifestContext.Default.BundledActPluginLock);
        if (!ResourcePackManager.HasSilverDasherChannel)
            manifest.Plugins.RemoveAll(p => p.Id == "silverdasher");
        if (manifest.SchemaVersion != 1 ||
            !manifest.Plugins.Select(p => p.Id).Order().SequenceEqual(ExtensionPolicy.Order.Order()))
            throw new InvalidDataException("Invalid extension manifest.");
        Plugins = manifest.Plugins;
    }

    public bool IsAllowedToLoad(InstalledActPlugin installed)
    {
        var manifest = installed.Manifest;
        var plugin = Plugins.FirstOrDefault(p => p.Id == manifest.Id);
        if (plugin == null || manifest.UserInstalled || installed.HasVersionMismatch || !ActPluginPackageInstaller.HasExpectedEntry(manifest) ||
            !configuration.BundledPluginDisclosureKeys.TryGetValue(plugin.Id, out var key)) return false;
        if (key == GetDisclosureKey(plugin))
        {
            if (IsCurrentPackage(installed, plugin)) return true;
            // The original profile key covered the DLL but omitted the CN language pack.
            return plugin.Id == "triggernometry" && IsCurrentPackage(installed, plugin with
            {
                TranslationSha256 = "3854c3bdf3171ec034c93b25fa70e603f20fb6316ed1ae9f374ec686c4706d0c",
            });
        }
        if (manifest.EntryAssembly.Replace('\\', '/') != ExpectedEntry(plugin)) return false;
        var prefix = $"{manifest.Id}|{manifest.Version}|{manifest.SourceSha256}|{manifest.SourcePackageSha256}";
        try
        {
            if (key.StartsWith(prefix + "|", StringComparison.Ordinal))
                return key == ManagedKey(installed);
            // Earlier loose installs recorded the entry hash directly in the profile.
            return key == prefix && plugin.RelativePackage.Length == 0 && manifest.SourcePackageSha256.Length == 0 &&
                ResourcePackManager.FileMatches(Path.Combine(installed.InstallDirectory, manifest.EntryAssembly), manifest.SourceSha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string ExpectedEntry(BundledActPluginDescriptor plugin)
        => plugin.RelativePackage.Length == 0 ? Path.GetFileName(plugin.RelativeAssembly) : plugin.RelativeAssembly;

    private static string ManagedKey(InstalledActPlugin installed)
    {
        var manifest = installed.Manifest;
        var root = installed.InstallDirectory;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var options = new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var path in Directory.EnumerateFiles(root, "*", options).Order(StringComparer.OrdinalIgnoreCase))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (!relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !relative.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) &&
                relative != "zh-CN.triglations.xml") continue;
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            using var stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        return $"{manifest.Id}|{manifest.Version}|{manifest.SourceSha256}|{manifest.SourcePackageSha256}|{Convert.ToHexString(hash.GetHashAndReset())}";
    }

    internal Task<string> DownloadAsync(BundledActPluginDescriptor plugin, CancellationToken token,
        ExtensionOperation? operation = null)
    {
        if (!Plugins.Contains(plugin)) throw new InvalidDataException($"Unknown extension: {plugin.Id}.");
        return DownloadReleaseAsync(plugin, token, operation);
    }

    private async Task<string> DownloadReleaseAsync(BundledActPluginDescriptor plugin,
        CancellationToken token, ExtensionOperation? operation)
    {
        if (plugin.Id == "silverdasher")
            return await downloads.DownloadSilverDasherAsync(plugin, token, operation).ConfigureAwait(false);
        var component = "act-" + plugin.Id;
        var packaged = !string.IsNullOrWhiteSpace(plugin.RelativePackage);
        var hash = packaged ? plugin.PackageSha256 : plugin.Sha256;
        var folder = Path.Combine(downloads.RuntimeDirectory(component), hash);
        var path = Path.Combine(folder, Path.GetFileName(packaged ? plugin.RelativePackage : plugin.RelativeAssembly));
        await using var lease = await downloads.LockComponentAsync(component, token).ConfigureAwait(false);
        var total = plugin.Size + plugin.TranslationSize;
        await downloads.EnsureFileAsync(path, plugin.DownloadUrl, hash, plugin.Size, token,
            operation?.TrackFile(0, total)).ConfigureAwait(false);
        if (plugin.TranslationUrl.Length > 0)
            await downloads.EnsureFileAsync(Path.Combine(folder, "zh-CN.triglations.xml"), plugin.TranslationUrl,
                plugin.TranslationSha256, plugin.TranslationSize, token,
                operation?.TrackFile(plugin.Size, total)).ConfigureAwait(false);
        return path;
    }

    private static BundledActPluginDescriptor InstalledRelease(BundledActPluginDescriptor fallback, InstalledActPlugin installed)
    {
        var manifest = installed.Manifest;
        var current = fallback with
        {
            Version = manifest.Version, Sha256 = manifest.SourceSha256,
            PackageSha256 = manifest.SourcePackageSha256,
        };
        if (fallback.Id == "triggernometry")
        {
            var path = Path.Combine(installed.InstallDirectory, "zh-CN.triglations.xml");
            if (File.Exists(path))
            {
                using var file = File.OpenRead(path);
                current.TranslationSha256 = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
            }
        }
        return current;
    }

    internal async Task<ExtensionBackup?> InstallAsync(BundledActPluginDescriptor plugin, CancellationToken token,
        Func<Task>? beforeInstall = null, ExtensionOperation? operation = null, bool automatic = false)
    {
        token.ThrowIfCancellationRequested();
        if (!Plugins.Contains(plugin)) throw new InvalidDataException($"Unknown extension: {plugin.Id}.");
        var installed = installer.Discover(configuration.DisabledActPluginIds)
            .FirstOrDefault(item => item.Manifest.Id == plugin.Id);
        configuration.BundledPluginDisclosureKeys.TryGetValue(plugin.Id, out var previousKey);
        if (automatic && (previousKey == null || installed is not { Enabled: true, Manifest.UserInstalled: false }))
            return null;

        var authorized = installed != null && IsAllowedToLoad(installed);
        var localVersion = installed == null ? new Version(0, 0) : ResourcePackManager.ReleaseVersion(installed.DisplayVersion);
        var minimum = ResourcePackManager.ReleaseVersion(plugin.Version);
        var keep = authorized && localVersion >= minimum;
        var reference = keep ? InstalledRelease(plugin, installed!) : plugin;
        ExtensionRelease? latest = null;
        if (plugin.Id == "silverdasher" && !keep) operation ??= new ExtensionOperation();
        if (operation != null)
        {
            try
            {
                latest = await downloads.FindReleaseAsync(reference, keep ? localVersion : minimum, operation, token,
                        needsInstall: !keep)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                downloads.ReportUpdateFailure(plugin.Id, ex);
                operation.UpdateWarning = "检查更新失败";
            }
        }
        token.ThrowIfCancellationRequested();
        var candidate = latest?.Plugin ?? plugin;
        if (latest == null && keep)
        {
            if (!automatic && beforeInstall != null) await beforeInstall().ConfigureAwait(false);
            return null;
        }
        if (installed != null && localVersion > ResourcePackManager.ReleaseVersion(candidate.Version))
            throw new InvalidDataException($"本地 {installed.DisplayVersion} 较新，未覆盖。请稍后重试版本校验。");
        var current = installed != null && IsCurrentPackage(installed, candidate);
        string? source = null;
        bool CanReactivate() => !automatic && authorized && operation != null && !token.IsCancellationRequested &&
            installed != null && IsAllowedToLoad(installed);
        void Warn(Exception ex)
        {
            downloads.ReportUpdateFailure(plugin.Id, ex);
            operation!.UpdateWarning = $"更新失败，继续使用 {installed!.DisplayVersion}。";
        }
        try
        {
            if (!current)
                source = latest?.CachedPath ?? await DownloadReleaseAsync(candidate, token, operation).ConfigureAwait(false);
        }
        catch (Exception ex) when (CanReactivate())
        {
            Warn(ex);
            if (beforeInstall != null) await beforeInstall().ConfigureAwait(false);
            return null;
        }
        if (beforeInstall != null) await beforeInstall().ConfigureAwait(false);
        var approval = GetDisclosureKey(plugin);
        string? backup = null;
        if (source != null)
        {
            operation?.Set("安装中");
            try
            {
                await installer.InstallAsync(source, token, expectedPluginId: candidate.Id,
                    expectedSha256: candidate.Sha256, expectedPackageSha256: candidate.PackageSha256,
                    validateStaging: staged =>
                    {
                        if (!IsCurrentPackage(staged, candidate))
                            throw new InvalidDataException($"Invalid staged extension: {candidate.Id}.");
                        if (latest != null) approval = ManagedKey(staged);
                    }, onBackup: path => backup = path).ConfigureAwait(false);
            }
            catch (Exception ex) when (CanReactivate())
            {
                Warn(ex);
                return null;
            }
        }
        else if (latest != null) approval = ManagedKey(installed!);

        SetApproval(plugin.Id, approval);
        return backup != null && authorized && previousKey != null ? new(plugin.Id, backup, previousKey) : null;
    }

    internal async Task RestoreAsync(ExtensionBackup backup, CancellationToken token)
    {
        await installer.RestoreAsync(backup, token).ConfigureAwait(false);
        SetApproval(backup.Id, backup.Approval);
    }

    private void SetApproval(string id, string key)
    {
        configuration.BundledPluginDisclosureKeys = new(configuration.BundledPluginDisclosureKeys, StringComparer.OrdinalIgnoreCase)
        {
            [id] = key,
        };
    }

    private static string GetDisclosureKey(BundledActPluginDescriptor plugin)
        => $"{plugin.Id}|{plugin.Version}|{plugin.Sha256}|{plugin.PackageSha256}";

    private static bool IsCurrentPackage(InstalledActPlugin installed, BundledActPluginDescriptor pinned)
    {
        var manifest = installed.Manifest;
        if (manifest.UserInstalled || installed.HasVersionMismatch || manifest.Version != pinned.Version ||
            !ActPluginPackageInstaller.HasExpectedEntry(manifest) ||
            !pinned.Sha256.Equals(manifest.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !pinned.PackageSha256.Equals(manifest.SourcePackageSha256, StringComparison.OrdinalIgnoreCase))
            return false;

        var directory = Path.GetFullPath(installed.InstallDirectory);
        var entry = Path.GetFullPath(manifest.EntryAssembly, directory);
        if (!entry.Equals(Path.GetFullPath(ExpectedEntry(pinned), directory), StringComparison.OrdinalIgnoreCase) ||
            !ResourcePackManager.FileMatches(entry, pinned.Sha256)) return false;
        if (pinned.TranslationSha256.Length != 0 &&
            !ResourcePackManager.FileMatches(Path.Combine(directory, "zh-CN.triglations.xml"), pinned.TranslationSha256)) return false;
        foreach (var (name, sha256) in pinned.Companions)
        {
            if (!ResourcePackManager.FileMatches(Path.GetFullPath(name, directory), sha256)) return false;
        }
        return true;
    }
}
