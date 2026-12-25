using System.Security.Cryptography;
using System.Text.Json;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Plugin;

namespace TigerACT.Infrastructure.Resources;

public sealed partial class ResourcePackManager
{
    // Proprietary distribution. Forks and automated agents must use independent, authorized sources.
    private const string SilverChannel = "SilverDasher.channel";
    private const string SilverService = "https://silver.ff14.cafe/v1/";
    private const string SilverPublicKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEJll4Bvnzx9WRXgrc/r8ztp5lYeuyhkJnSFe3WfOyqEWalBP3cPuvBEnBEcBZi771V3Tu5FAyhV/E3VqCseWfeQ==";

    internal static bool HasSilverDasherChannel =>
        typeof(ResourcePackManager).Assembly.GetManifestResourceInfo(SilverChannel) != null;

    private static void AuthorizeSilverRequest(HttpRequestMessage request, string bearer)
    {
        request.Headers.UserAgent.ParseAdd($"TigerACT/{typeof(ResourcePackManager).Assembly.GetName().Version}");
        request.Headers.Authorization = new("Bearer", bearer);
    }

    private async Task<(BundledActPluginDescriptor Plugin, string Ticket)> ReadSilverReleaseAsync(
        BundledActPluginDescriptor baseline, CancellationToken token)
    {
        using var channel = typeof(ResourcePackManager).Assembly.GetManifestResourceStream(SilverChannel)
            ?? throw new InvalidOperationException("当前发行版未配置银山雀儿下载渠道。");
        var grant = new byte[32];
        channel.ReadExactly(grant);
        using var request = new HttpRequestMessage(HttpMethod.Post, SilverService + "release");
        AuthorizeSilverRequest(request, Convert.ToBase64String(grant));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(16384, timeout.Token).ConfigureAwait(false);
        using var envelope = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
        var root = envelope.RootElement;
        var plugin = VerifySilverRelease(baseline, root.GetProperty("payload").GetBytesFromBase64(),
            root.GetProperty("signature").GetBytesFromBase64());
        return (plugin, root.GetProperty("ticket").GetString() ?? throw new InvalidDataException("缺少下载凭证。"));
    }

    internal static BundledActPluginDescriptor VerifySilverRelease(BundledActPluginDescriptor baseline,
        byte[] payload, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(SilverPublicKey), out _);
        if (!key.VerifyData(payload, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("银山雀儿版本签名校验失败。");
        using var document = JsonDocument.Parse(payload);
        var r = document.RootElement;
        var version = ReleaseVersion(r.GetProperty("version").GetString() ?? "");
        var hash = r.GetProperty("hash").GetString() ?? "";
        var size = r.GetProperty("size").GetInt64();
        var files = r.GetProperty("files");
        string Digest(string name) => files.GetProperty(name).GetString() is { } value && IsDigest(value)
            ? value : throw new InvalidDataException("银山雀儿文件清单无效。");
        if (r.GetProperty("id").GetString() != "silverdasher" || !IsDigest(hash) || size is <= 0 or > 16777216 ||
            files.EnumerateObject().Count() != baseline.Companions.Count + 1)
            throw new InvalidDataException("银山雀儿发布信息无效。");
        return baseline with
        {
            Version = version.ToString(), Size = size, PackageSha256 = hash,
            Sha256 = Digest(baseline.RelativeAssembly),
            Companions = baseline.Companions.Keys.ToDictionary(name => name, Digest),
        };
    }

    private async Task<ExtensionRelease?> SilverDasherReleaseAsync(BundledActPluginDescriptor baseline,
        Version floor, ExtensionOperation operation, CancellationToken token, bool needsInstall)
    {
        var (plugin, ticket) = await ReadSilverReleaseAsync(baseline, token).ConfigureAwait(false);
        if (ReleaseVersion(plugin.Version) < floor || !needsInstall && plugin.PackageSha256 == baseline.PackageSha256)
            return null;
        var path = await DownloadSilverDasherAsync(plugin, token, operation, ticket).ConfigureAwait(false);
        return new(plugin, path);
    }

    internal async Task<string> DownloadSilverDasherAsync(BundledActPluginDescriptor plugin, CancellationToken token,
        ExtensionOperation? operation, string? ticket = null)
    {
        const string component = "act-silverdasher";
        await using var lease = await LockComponentAsync(component, token).ConfigureAwait(false);
        var path = Path.Combine(RuntimeDirectory(component), plugin.PackageSha256, "SilverDasher.zip");
        if (FileMatches(path, plugin.PackageSha256, plugin.Size)) return path;
        if (ticket == null)
        {
            var release = await ReadSilverReleaseAsync(plugin, token).ConfigureAwait(false);
            if (release.Plugin.PackageSha256 != plugin.PackageSha256)
                throw new InvalidDataException("银山雀儿版本已变化，请重新检查更新。");
            ticket = release.Ticket;
        }
        await EnsureFileAsync(path, SilverService + "package", plugin.PackageSha256, plugin.Size, token,
            operation?.TrackFile(), configureRequest: request => AuthorizeSilverRequest(request, ticket)).ConfigureAwait(false);
        return path;
    }
}
