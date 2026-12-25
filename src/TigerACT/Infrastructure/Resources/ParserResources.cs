using System.IO.Compression;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace TigerACT.Infrastructure.Resources;

internal sealed class ParserResources(ResourcePackManager downloads, string? nugetPackages = null)
{
    private const string NuGetBase = "https://api.nuget.org/v3-flatcontainer/";
    internal sealed record FilePin(string Name, string DownloadUrl, string Sha256, long Size,
        string? Entry = null, string? EntrySha256 = null)
    {
        internal string AssemblyFile => Path.GetFileName(Entry ?? Name);
        internal string Digest => EntrySha256 ?? Sha256;
    }

    internal sealed record Manifest(FilePin[] Files);
    private static readonly FilePin[] Files = ResourcePackManager.ReadLock("parser.lock.json", RuntimeManifestContext.Default.Manifest)
        .Files.Where(f => f.Name != "SafeMemoryReader.dll").ToArray();
    private static readonly string Key = "parser-" + Convert.ToHexString(SHA256.HashData(
        Encoding.ASCII.GetBytes(string.Concat(Files.Select(f => f.Sha256)))))[..16];
    private volatile bool ready;

    internal string DirectoryPath { get; } = downloads.RuntimeDirectory(Key);

    internal async Task EnsureAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ready) return;
        await using var lease = await downloads.LockComponentAsync(Key, token).ConfigureAwait(false);
        if (ready) return;
        await Parallel.ForEachAsync(Files, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
            PrepareFileAsync).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        var context = AssemblyLoadContext.GetLoadContext(typeof(ParserResources).Assembly)!;
        foreach (var pin in Files)
        {
            var path = Path.Combine(DirectoryPath, pin.AssemblyFile);
            var assembly = context.LoadFromAssemblyPath(path);
            if (!string.Equals(assembly.GetName().Name, Path.GetFileNameWithoutExtension(pin.AssemblyFile),
                    StringComparison.OrdinalIgnoreCase))
                throw new FileLoadException($"Unexpected assembly name for {pin.Name}.");
        }
        ready = true;
    }

    internal async ValueTask PrepareFileAsync(FilePin pin, CancellationToken token)
    {
        var target = Path.Combine(DirectoryPath, pin.AssemblyFile);
        if (pin.Entry is null)
        {
            await downloads.EnsureFileAsync(target, pin.DownloadUrl, pin.Sha256, pin.Size, token).ConfigureAwait(false);
            return;
        }

        if (ResourcePackManager.FileMatches(target, pin.Digest)) return;
        using var archive = await OpenArchiveAsync(pin, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var staging = target + ".tmp";
        try
        {
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
            var entry = zip.GetEntry(pin.Entry) ?? throw new InvalidDataException($"Missing {pin.Entry}.");
            entry.ExtractToFile(staging, overwrite: true);
            if (!ResourcePackManager.FileMatches(staging, pin.Digest))
                throw new InvalidDataException($"Invalid runtime assembly: {pin.AssemblyFile}.");
            token.ThrowIfCancellationRequested();
            File.Move(staging, target, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    private async Task<FileStream> OpenArchiveAsync(FilePin pin, CancellationToken token)
    {
        var path = Path.Combine(DirectoryPath, pin.Name);
        string? fallback = null;
        if (pin.DownloadUrl.StartsWith(NuGetBase, StringComparison.OrdinalIgnoreCase))
        {
            var root = nugetPackages ?? Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            var cached = Path.Combine(root, pin.DownloadUrl[NuGetBase.Length..]);
            if (TryOpenPackage(cached, pin) is { } package) return package;
            fallback = $"https://globalcdn.nuget.org/packages/{pin.Name}";
        }
        await downloads.EnsureFileAsync(path, pin.DownloadUrl, pin.Sha256, pin.Size, token, fallbackUrl: fallback)
            .ConfigureAwait(false);
        return File.OpenRead(path);
    }

    private static FileStream? TryOpenPackage(string path, FilePin pin)
    {
        FileStream? stream = null;
        try
        {
            stream = File.OpenRead(path);
            if (stream.Length == pin.Size &&
                Convert.ToHexString(SHA256.HashData(stream)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                stream.Position = 0;
                return stream;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        stream?.Dispose();
        return null;
    }

    internal static void VerifyHostFile(string source)
    {
        var name = Path.GetFileName(source);
        var pin = Files.Single(f => f.AssemblyFile == name);
        if (!ResourcePackManager.FileMatches(source, pin.Digest))
            throw new InvalidDataException($"解析器文件校验失败，无法启动扩展。{name}");
    }
}
