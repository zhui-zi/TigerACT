using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TigerACT.Compatibility.Cactbot;
using TigerACT.Compatibility.PluginHost;

namespace TigerACT.Infrastructure.Resources;

public sealed partial class ResourcePackManager
{
    internal static T ReadLock<T>(string file, JsonTypeInfo<T> typeInfo)
    {
        using var input = typeof(ResourcePackManager).Assembly.GetManifestResourceStream(file)
            ?? throw new InvalidDataException($"Missing runtime manifest: {file}");
        return JsonSerializer.Deserialize(input, typeInfo)
            ?? throw new InvalidDataException($"Empty runtime manifest: {file}");
    }

    internal string RuntimeDirectory(string component) => Path.Combine(cacheDirectory, component);

    internal static bool FileMatches(string path, string sha256, long? size = null)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || (size.HasValue && file.Length != size)) return false;
            using var input = file.OpenRead();
            return Convert.ToHexString(SHA256.HashData(input)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal async Task EnsureFileAsync(string path, string url, string sha256, long size, CancellationToken token,
        IProgress<ResourcePackDownloadProgress>? progress = null, string? fallbackUrl = null,
        Action<HttpRequestMessage>? configureRequest = null)
    {
        static bool IsHttps(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
        path = Path.GetFullPath(path);
        if (!path.StartsWith(cacheDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !IsHttps(url) || (fallbackUrl != null && !IsHttps(fallbackUrl)) ||
            sha256.Length != 64 || !sha256.All(Uri.IsHexDigit) || size is <= 0 or > 128 * 1024 * 1024)
            throw new InvalidDataException("Invalid runtime asset.");
        token.ThrowIfCancellationRequested();
        if (FileMatches(path, sha256, size)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partial = path + ".part";
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(75));
                if (File.Exists(partial) && new FileInfo(partial).Length >= size) File.Delete(partial);
                progress?.Report(new(File.Exists(partial) ? new FileInfo(partial).Length : 0, size,
                    attempt == 0 ? DownloadPhase.Connecting : DownloadPhase.Retrying));
                var source = attempt == 0 ? url : fallbackUrl ?? url;
                await DownloadWithResumeAsync(source, partial, size, timeout.Token, progress,
                    fastFailover: attempt == 0 && fallbackUrl != null,
                    configureRequest: source == url ? configureRequest : null).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                progress?.Report(new(new FileInfo(partial).Length, size, DownloadPhase.Verifying));
                if (!FileMatches(partial, sha256, size))
                {
                    File.Delete(partial);
                    throw new InvalidDataException($"{Path.GetFileName(path)} 文件校验失败。");
                }
                File.Move(partial, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
            {
                if (ex is InvalidDataException or HttpRequestException { StatusCode: System.Net.HttpStatusCode.RequestedRangeNotSatisfiable })
                    File.Delete(partial);
                if (attempt + 1 == DownloadAttemptsPerSource)
                    throw new IOException($"下载 {Path.GetFileName(path)} 失败。{ex.Message}", ex);
                await Task.Delay(350, token).ConfigureAwait(false);
            }
        }
    }

    internal Task<FileStream> LockComponentAsync(string component, CancellationToken token)
        => AcquireInstallLockAsync(component, token);
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ParserResources.Manifest))]
[JsonSerializable(typeof(BundledActPluginLock))]
[JsonSerializable(typeof(BundledCactbotManager.Descriptor))]
internal partial class RuntimeManifestContext : JsonSerializerContext;
