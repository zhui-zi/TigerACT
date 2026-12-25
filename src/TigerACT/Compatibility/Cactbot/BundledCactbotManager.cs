using TigerACT.Infrastructure.Resources;
using TigerACT.Plugin;

namespace TigerACT.Compatibility.Cactbot;

public sealed class BundledCactbotManager(ResourcePackManager downloads, CactbotPackageInstaller installer)
{
    internal sealed record Descriptor(int SchemaVersion, string Version, string ProjectUrl, string DownloadUrl, string RelativeArchive,
        string Sha256, long Size);

    private readonly Descriptor package = ResourcePackManager.ReadLock("bundled-cactbot.lock.json", RuntimeManifestContext.Default.Descriptor);
    private volatile string? installedVersion = DisplayVersion(installer.InstalledVersion);
    public string BundledVersion => installedVersion ?? package.Version;
    internal string ProjectUrl => package.ProjectUrl;

    private static string? DisplayVersion(Version? version)
        => version == null ? null : version.Revision == 0 ? version.ToString(3) : version.ToString();

    public Task<bool> EnsureCurrentAsync(CancellationToken token) => EnsureCurrentAsync(token, null);

    internal async Task<bool> EnsureCurrentAsync(CancellationToken token, ExtensionOperation? operation)
    {
        if (package.SchemaVersion != 1) throw new InvalidDataException("Invalid Cactbot manifest.");
        await using var lease = await downloads.LockComponentAsync("cactbot", token).ConfigureAwait(false);
        var local = installer.InstalledVersion;
        var installed = installer.IsInstalled ? local : null;
        var baseline = ResourcePackManager.ReleaseVersion(package.Version);
        if (operation != null)
        {
            try
            {
                operation.Set("检查更新");
                var release = await downloads.GitHubReleaseAsync("OverlayPlugin/cactbot", token).ConfigureAwait(false);
                if (release.Version > baseline && (local == null || release.Version > local ||
                    installed == null && release.Version == local))
                    return await InstallAsync(release, operation, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                downloads.ReportUpdateFailure("cactbot", ex);
                operation.UpdateWarning = "更新失败";
                if (installed != null) return false;
            }
        }
        if (installed != null && installed >= baseline) return false;
        if (local > baseline) throw new InvalidDataException($"Cactbot {local} 文件不完整，请稍后重试更新。");
        return await InstallAsync(new(baseline, package.DownloadUrl, package.Sha256, package.Size), operation, token)
            .ConfigureAwait(false);
    }

    private async Task<bool> InstallAsync(ReleaseAsset release, ExtensionOperation? operation, CancellationToken token)
    {
        var path = Path.Combine(downloads.RuntimeDirectory("cactbot"), release.Sha256, Path.GetFileName(release.Url));
        await downloads.EnsureFileAsync(path, release.Url, release.Sha256, release.Size, token, operation?.TrackFile())
            .ConfigureAwait(false);
        operation?.Set("安装中");
        await installer.InstallAsync(path, token, release.Version).ConfigureAwait(false);
        installedVersion = DisplayVersion(release.Version);
        return true;
    }
}
