using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Plugin;
using TigerACT.Protocol;

namespace TigerACT.Infrastructure.Resources;

internal sealed record ReleaseAsset(Version Version, string Url, string Sha256, long Size);
internal sealed record ExtensionRelease(BundledActPluginDescriptor Plugin, string? CachedPath = null);

public sealed partial class ResourcePackManager
{
    internal const string ChineseChannel = "https://1824544011.cdn.123clouddisk.com/1824544011/Triggernometry_Release_CN/";
    private const int MaxMetadata = 512 * 1024;
    private const int MaxLibrary = 32 * 1024 * 1024;

    internal static Version ReleaseVersion(string value)
    {
        if (!Version.TryParse(value.TrimStart('v', 'V'), out var v))
            throw new InvalidDataException($"Invalid release version: {value}");
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
    }

    internal void ReportUpdateFailure(string id, Exception ex)
        => logger.Warning($"Update check for {id}: {ex.GetBaseException().Message}");

    internal async Task<ReleaseAsset> GitHubReleaseAsync(string repository, CancellationToken token)
    {
        var url = $"https://api.github.com/repos/{repository}/releases/latest";
        var json = await ReadPublishedAsync(url, MaxMetadata, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var item = document.RootElement;
        var tag = item.GetProperty("tag_name").GetString() ?? "";
        var version = ReleaseVersion(tag);
        if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean() ||
            tag.Length > 50 || !tag.TrimStart('v', 'V').All(c => char.IsAsciiDigit(c) || c == '.'))
            throw new InvalidDataException("Invalid stable release tag.");
        var file = repository switch
        {
            "MnFeN/Simulant" => "Simulant.dll",
            "Natsukage/PostNamazu" => "PostNamazu.zip",
            "OverlayPlugin/cactbot" => $"cactbot-{tag.TrimStart('v', 'V')}.zip",
            _ => throw new InvalidDataException("Unknown extension publisher."),
        };
        var asset = item.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == file);
        var expected = $"https://github.com/{repository}/releases/download/{tag}/{file}";
        var digest = asset.GetProperty("digest").GetString() ?? "";
        var size = asset.GetProperty("size").GetInt64();
        if (asset.GetProperty("browser_download_url").GetString() != expected ||
            !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            !IsDigest(digest[7..]) || size is <= 0 or > 128 * 1024 * 1024)
            throw new InvalidDataException("Invalid GitHub release asset.");
        return new(version, expected, digest[7..].ToLowerInvariant(), size);
    }

    private static bool IsDigest(string hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private async Task<byte[]> ReadPublishedAsync(string url, int limit, CancellationToken token,
        ExtensionOperation? operation = null, string? stamp = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(limit <= MaxMetadata ? 8 : 20));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("TigerACT/0.2");
        if (stamp != null && File.Exists(stamp) && DateTimeOffset.TryParse(File.ReadAllText(stamp), out var since))
            request.Headers.IfModifiedSince = since;
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Insecure publisher redirect.");
        if (stamp != null && response.StatusCode == System.Net.HttpStatusCode.NotModified)
            return [];
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length > limit || length <= 0) throw new InvalidDataException("Invalid publisher response size.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var output = new MemoryStream((int)(length ?? 0));
        var buffer = new byte[32768];
        var progress = operation?.TrackFile();
        int count;
        while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > limit) throw new InvalidDataException("Publisher response exceeds the size limit.");
            output.Write(buffer, 0, count);
            if (length.HasValue) progress?.Report(new(output.Length, length.Value));
        }
        if (output.Length == 0 || length.HasValue && output.Length != length)
            throw new InvalidDataException("Incomplete publisher response.");
        operation?.Set("校验中");
        var data = output.ToArray();
        if (stamp != null && response.Content.Headers.LastModified is { } modified)
        {
            var key = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var folder = Path.GetDirectoryName(stamp)!;
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, key + ".modified"), modified.ToString("R"));
        }
        return data;
    }

    internal async Task<ExtensionRelease?> FindReleaseAsync(BundledActPluginDescriptor baseline,
        Version floor, ExtensionOperation operation, CancellationToken token, bool needsInstall = false)
    {
        operation.Set("检查更新");
        switch (baseline.Id)
        {
            case "silverdasher":
                return await SilverDasherReleaseAsync(baseline, floor, operation, token, needsInstall).ConfigureAwait(false);
            case "postnamazu":
                return await PostNamazuAsync(baseline, floor, operation, token).ConfigureAwait(false);
            case "triggernometry":
                return await TriggernometryAsync(baseline, floor, operation, token).ConfigureAwait(false);
            case "simulant":
            {
                var release = await GitHubReleaseAsync("MnFeN/Simulant", token).ConfigureAwait(false);
                if (release.Version <= floor) return null;
                if (release.Version > HostProtocol.LastAdaptedSimulantVersion)
                {
                    operation.UpdateWarning = $"仿生石 {release.Version} 需要新版宿主，当前支持至 {HostProtocol.LastAdaptedSimulantVersion}。";
                    return null;
                }
                return new(baseline with
                {
                    Version = release.Version.ToString(), DownloadUrl = release.Url,
                    Sha256 = release.Sha256, Size = release.Size,
                });
            }
            default:
                throw new InvalidDataException("Unknown extension.");
        }
    }

    private async Task<ExtensionRelease?> PostNamazuAsync(BundledActPluginDescriptor baseline, Version floor,
        ExtensionOperation operation, CancellationToken token)
    {
        var official = GitHubReleaseAsync("Natsukage/PostNamazu", token);
        ExtensionRelease? chinese = null;
        Exception? failure = null;
        try
        {
            var data = await ReadPublishedAsync(ChineseChannel + "PostNamazu.dll", MaxLibrary, token, operation,
                Stamp(baseline.Id, baseline.Sha256)).ConfigureAwait(false);
            if (data.Length != 0)
                chinese = StageLibrary(baseline, data, floor, null, null, token);
        }
        catch (Exception ex)
        {
            failure = ex;
            if (!token.IsCancellationRequested) ReportUpdateFailure(baseline.Id, ex);
        }
        try
        {
            var release = await official.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var best = chinese == null ? floor : ReleaseVersion(chinese.Plugin.Version);
            if (release.Version <= best)
            {
                if (failure != null) operation.UpdateWarning = "国服更新源暂不可用，已检查 GitHub 正式版。";
                return chinese;
            }
            var zipPath = Path.Combine(RuntimeDirectory("act-postnamazu"), release.Sha256, "PostNamazu.zip");
            await EnsureFileAsync(zipPath, release.Url, release.Sha256, release.Size, token, operation.TrackFile())
                .ConfigureAwait(false);
            using var zip = ZipFile.OpenRead(zipPath);
            var dll = zip.Entries.Single(x => x.FullName == "PostNamazu.dll");
            if (dll.Length is <= 0 or > MaxLibrary) throw new InvalidDataException("Invalid PostNamazu archive.");
            var data = new byte[dll.Length];
            await using var input = dll.Open();
            await input.ReadExactlyAsync(data, token).ConfigureAwait(false);
            return StageLibrary(baseline, data, floor, release.Version, null, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            if (chinese == null && failure != null) throw new AggregateException(failure, ex);
            ReportUpdateFailure(baseline.Id, ex);
            operation.UpdateWarning = "GitHub 更新源暂不可用，已检查国服版。";
            return chinese;
        }
    }

    private string Stamp(string id, string sha)
        => Path.Combine(RuntimeDirectory("act-" + id), "checks", sha.ToLowerInvariant() + ".modified");

    private async Task<ExtensionRelease?> TriggernometryAsync(BundledActPluginDescriptor baseline,
        Version floor, ExtensionOperation operation, CancellationToken token)
    {
        var xml = await ReadPublishedAsync(ChineseChannel + "UpdateManifest.xml", MaxMetadata, token)
            .ConfigureAwait(false);
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new MemoryStream(xml), settings);
        var manifest = XElement.Load(reader);
        if (manifest.Name != "UpdateManifest") throw new InvalidDataException("Invalid Triggernometry release feed.");
        var version = ReleaseVersion((string?)manifest.Attribute("Version") ?? "");
        if (version < floor) return null;
        var needsDll = version > floor || version > ReleaseVersion(baseline.Version);
        var translation = await ReadPublishedAsync(ChineseChannel + "zh-CN.triglations.xml", 4 * 1024 * 1024,
            token, needsDll ? operation : null, needsDll ? null : Stamp(baseline.Id, baseline.TranslationSha256))
            .ConfigureAwait(false);
        if (!needsDll && (translation.Length == 0 ||
            Convert.ToHexString(SHA256.HashData(translation)).Equals(baseline.TranslationSha256, StringComparison.OrdinalIgnoreCase)))
            return null;
        using (var xmlReader = XmlReader.Create(new MemoryStream(translation), settings))
        {
            if (xmlReader.MoveToContent() != XmlNodeType.Element || xmlReader.LocalName != "Language")
                throw new InvalidDataException("Invalid Triggernometry translation.");
            while (xmlReader.Read()) { }
        }
        var data = await ReadPublishedAsync(ChineseChannel + "Triggernometry.dll", MaxLibrary, token, operation)
            .ConfigureAwait(false);
        return StageLibrary(baseline, data, floor, version, translation, token);
    }

    private ExtensionRelease? StageLibrary(BundledActPluginDescriptor baseline, byte[] bytes, Version floor,
        Version? expectedVersion, byte[]? translation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var translationHash = translation == null ? null : Convert.ToHexString(SHA256.HashData(translation)).ToLowerInvariant();
        // Keep the DLL and its translation together without exceeding Windows version API path limits.
        var revision = translationHash == null ? sha :
            Convert.ToHexString(SHA256.HashData(Convert.FromHexString(sha + translationHash))).ToLowerInvariant();
        var folder = Path.Combine(RuntimeDirectory("act-" + baseline.Id), "published", revision);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Path.GetFileName(baseline.RelativeAssembly));
        var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            var assembly = AssemblyName.GetAssemblyName(temporary);
            var version = ReleaseVersion(FileVersionInfo.GetVersionInfo(temporary).FileVersion ?? "");
            if (assembly.Name != Path.GetFileNameWithoutExtension(file) ||
                expectedVersion != null && version != expectedVersion || assembly.Version != version)
                throw new InvalidDataException("Extension identity or version mismatch.");
            if (version < floor || version == floor && translation == null) return null;
            if (version == ReleaseVersion(baseline.Version) && !sha.Equals(baseline.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Extension binary changed without a version change.");
            File.Move(temporary, file, true);
            var plugin = baseline with { Version = version.ToString(), Sha256 = sha, Size = bytes.Length };
            if (translation != null)
            {
                var path = Path.Combine(folder, "zh-CN.triglations.xml");
                File.WriteAllBytes(temporary, translation);
                File.Move(temporary, path, true);
                plugin.TranslationSha256 = translationHash!;
                plugin.TranslationSize = translation.Length;
            }
            return new(plugin, file);
        }
        finally { TryDeleteFile(temporary); }
    }
}
