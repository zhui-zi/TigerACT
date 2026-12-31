using TigerACT.Infrastructure.Logging;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TigerACT.Infrastructure.Resources;

public sealed partial class ResourcePackManager : IDisposable
{
    private const int DownloadAttemptsPerSource = 2;
    private const int InstallLockAttempts = 1200;
    private readonly string cacheDirectory;
    private readonly PluginLogger logger;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;

    public ResourcePackManager(
        string pluginDirectory,
        string cacheDirectory,
        PluginLogger logger,
        HttpClient? httpClient = null)
    {
        _ = pluginDirectory;
        this.cacheDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        this.logger = logger;
        ownsHttpClient = httpClient is null;
        this.httpClient = httpClient ?? TigerACT.Protocol.FallbackDnsHttp.CreateClient();
        if (ownsHttpClient) this.httpClient.Timeout = TimeSpan.FromSeconds(45);
        Directory.CreateDirectory(this.cacheDirectory);
    }

    // For archives DACT does not publish itself (the FFLogs parser engine is Microsoft's own NuGet
    // package): the entry is pinned in code instead of read from this version's manifest. The
    // pinned archive is the only acceptable content, so there is neither a local directory to
    // migrate nor another version to fall back to; and because the pin does not change between
    // DACT versions, the verified cache is reused across updates.
    public async Task<string> ResolvePinnedAsync(
        ResourcePackEntry entry,
        CancellationToken cancellationToken,
        IProgress<ResourcePackDownloadProgress>? progress = null)
    {
        ValidateEntry(entry);
        var exact = GetContentDirectory(entry);
        if (IsInstalledPackValid(entry, exact))
        {
            return Path.Combine(exact, entry.ContentDirectory);
        }

        await using var installLock = await AcquireInstallLockAsync(entry.Id, cancellationToken)
            .ConfigureAwait(false);
        if (!IsInstalledPackValid(entry, exact))
        {
            await DownloadAndInstallAsync(entry, cancellationToken, progress).ConfigureAwait(false);
        }

        return Path.Combine(exact, entry.ContentDirectory);
    }

    private async Task DownloadAndInstallAsync(
        ResourcePackEntry entry,
        CancellationToken cancellationToken,
        IProgress<ResourcePackDownloadProgress>? progress)
    {
        var downloadDirectory = Path.Combine(cacheDirectory, ".downloads");
        Directory.CreateDirectory(downloadDirectory);
        var partialPath = Path.Combine(downloadDirectory, $"{entry.Id}-{entry.Sha256}.partial");
        if (File.Exists(partialPath))
        {
            var partialLength = new FileInfo(partialPath).Length;
            if (partialLength == entry.Size)
            {
                try
                {
                    // A process may stop after the final byte reaches disk but before install.
                    // Reusing that verified archive avoids a Range request beyond EOF (HTTP 416).
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateArchive(entry, partialPath);
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new ResourcePackDownloadProgress(entry.Size, entry.Size));
                    ExtractAndInstallAtomically(entry, partialPath);
                    TryDeleteFile(partialPath);
                    return;
                }
                catch (InvalidDataException)
                {
                    TryDeleteFile(partialPath);
                }
            }
            else if (partialLength > entry.Size)
            {
                TryDeleteFile(partialPath);
            }
        }

        Exception? lastFailure = null;
        for (var attempt = 1; attempt <= DownloadAttemptsPerSource; attempt++)
        {
            for (var index = 0; index < entry.Urls.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var url = entry.Urls[index];
                try
                {
                    await DownloadWithResumeAsync(
                            url,
                            partialPath,
                            entry.Size,
                            cancellationToken,
                            progress,
                            fastFailover: index + 1 < entry.Urls.Count)
                        .ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateArchive(entry, partialPath);
                    cancellationToken.ThrowIfCancellationRequested();
                    ExtractAndInstallAtomically(entry, partialPath);
                    TryDeleteFile(partialPath);
                    return;
                }
                catch (Exception ex) when (
                    ex is not OperationCanceledException ||
                    !cancellationToken.IsCancellationRequested)
                {
                    lastFailure = ex;
                    logger.Warning(
                        $"Resource pack {entry.Id} source failed (attempt {attempt}/{DownloadAttemptsPerSource}): {url}: {ex.GetBaseException().Message}");
                    if (ex is InvalidDataException or HttpRequestException { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable })
                    {
                        // A bad archive cannot be resumed safely from another mirror.
                        TryDeleteFile(partialPath);
                    }
                }
            }
        }

        throw new InvalidDataException(
            $"Every download source failed for resource pack {entry.Id}.",
            lastFailure);
    }

    private async Task DownloadWithResumeAsync(
        string url,
        string partialPath,
        long expectedLength,
        CancellationToken cancellationToken,
        IProgress<ResourcePackDownloadProgress>? progress,
        bool fastFailover = false, Action<HttpRequestMessage>? configureRequest = null)
    {
        var existingLength = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        configureRequest?.Invoke(request);
        if (existingLength > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingLength, null);
        }

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = TimeSpan.FromSeconds(fastFailover ? 12 : 45);
        idle.CancelAfter(timeout);
        using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                idle.Token)
            .ConfigureAwait(false);
        idle.CancelAfter(timeout);
        response.EnsureSuccessStatusCode();
        var append = existingLength > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (response.StatusCode == HttpStatusCode.PartialContent &&
            (response.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
                range.From != existingLength || range.Length != expectedLength || range.To != expectedLength - 1))
        {
            TryDeleteFile(partialPath);
            throw new InvalidDataException("Unexpected download range.");
        }
        await using var source = await response.Content.ReadAsStreamAsync(idle.Token)
            .ConfigureAwait(false);
        await using var destination = new FileStream(
            partialPath,
            append ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var received = append ? existingLength : 0;
        progress?.Report(new ResourcePackDownloadProgress(received, expectedLength));
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                idle.CancelAfter(timeout);
                var count = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                if (count == 0) break;
                received += count;
                if (received > expectedLength)
                    throw new InvalidDataException("Download exceeds the pinned file size.");
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                progress?.Report(new ResourcePackDownloadProgress(received, expectedLength));
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        destination.Flush(flushToDisk: true);
    }

    private void ExtractAndInstallAtomically(ResourcePackEntry entry, string archivePath)
    {
        var stagingRoot = Path.Combine(cacheDirectory, ".staging");
        Directory.CreateDirectory(stagingRoot);
        var staging = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var item in archive.Entries)
            {
                var destination = Path.GetFullPath(Path.Combine(staging, item.FullName));
                var prefix = staging.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Resource pack entry escapes its root: {item.FullName}");
                }

                if (string.IsNullOrEmpty(item.Name))
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                item.ExtractToFile(destination, overwrite: false);
            }

            var content = Path.Combine(staging, entry.ContentDirectory);
            ValidateExtractedContent(entry, content);
            WriteCompletionMarker(staging, entry);
            CommitStaging(entry, staging);
            staging = string.Empty;
        }
        finally
        {
            if (!string.IsNullOrEmpty(staging) && Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    public void Dispose()
    {
        if (ownsHttpClient)
        {
            httpClient.Dispose();
        }
    }

    private void CommitStaging(ResourcePackEntry entry, string staging)
    {
        var target = GetContentDirectory(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (Directory.Exists(target))
        {
            if (IsInstalledPackValid(entry, target))
            {
                Directory.Delete(staging, recursive: true);
                return;
            }

            var quarantine = target + $".corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            Directory.Move(target, quarantine);
        }
        Directory.Move(staging, target);
    }

    private bool IsInstalledPackValid(ResourcePackEntry entry, string root)
    {
        var marker = LoadCompletionMarker(root);
        var content = Path.Combine(root, entry.ContentDirectory);
        return marker is not null &&
               string.Equals(marker.Id, entry.Id, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(marker.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase) &&
               Directory.Exists(content) &&
               string.Equals(
                   ComputeDirectoryHash(content),
                   entry.ContentSha256,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateExtractedContent(ResourcePackEntry entry, string content)
    {
        if (!Directory.Exists(content) || !string.Equals(
                ComputeDirectoryHash(content),
                entry.ContentSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Extracted resource pack content hash is invalid: {entry.Id}");
        }
    }

    private static void ValidateArchive(ResourcePackEntry entry, string archivePath)
    {
        var file = new FileInfo(archivePath);
        if (file.Length != entry.Size)
        {
            throw new InvalidDataException(
                $"Resource pack {entry.Id} size mismatch. Expected {entry.Size}, got {file.Length}.");
        }
        using var stream = file.OpenRead();
        var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Resource pack {entry.Id} SHA-256 mismatch.");
        }
    }

    private async Task<FileStream> AcquireInstallLockAsync(
        string packId,
        CancellationToken cancellationToken)
    {
        var idRoot = Path.Combine(cacheDirectory, Sanitize(packId));
        Directory.CreateDirectory(idRoot);
        var lockPath = Path.Combine(idRoot, ".install.lock");
        for (var attempt = 0; attempt < InstallLockAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < InstallLockAttempts - 1)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        throw new IOException($"Timed out waiting for the resource pack lock: {packId}");
    }

    private static ResourcePackEntry? LoadCompletionMarker(string root)
        => ReadJson<ResourcePackEntry>(Path.Combine(root, ".complete.json"));

    private static void WriteCompletionMarker(string root, ResourcePackEntry entry)
        => WriteJsonAtomically(Path.Combine(root, ".complete.json"), entry);

    private string GetContentDirectory(ResourcePackEntry entry)
        => Path.Combine(cacheDirectory, Sanitize(entry.Id), entry.Sha256.ToLowerInvariant());

    private static void ValidateEntry(ResourcePackEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Id) ||
            string.IsNullOrWhiteSpace(entry.Version) ||
            string.IsNullOrWhiteSpace(entry.FileName) ||
            entry.Size <= 0 ||
            entry.Sha256.Length != 64 ||
            entry.ContentSha256.Length != 64 ||
            string.IsNullOrWhiteSpace(entry.ContentDirectory) ||
            entry.ContentDirectory.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0 ||
            entry.Urls.Count < 1)
        {
            throw new InvalidDataException($"Resource pack manifest entry is invalid: {entry.Id}");
        }
    }

    public static string ComputeDirectoryHash(string directory)
    {
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var aggregate = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            var relative = file[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
            aggregate.AppendData(Encoding.UTF8.GetBytes(relative));
            aggregate.AppendData([0]);
            using var stream = File.OpenRead(file);
            aggregate.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(aggregate.GetHashAndReset()).ToLowerInvariant();
    }

    private static T? ReadJson<T>(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private static void WriteJsonAtomically<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temporary);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Sanitize(string value)
        => new(value.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_'
            ? character
            : '_').ToArray());

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };
}

public sealed record ResourcePackEntry(
    string Id,
    string Version,
    string FileName,
    long Size,
    string Sha256,
    string ContentDirectory,
    string ContentSha256,
    IReadOnlyList<string> Urls);
