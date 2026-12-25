using System.IO.Compression;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace TigerACT.Infrastructure.Resources;

internal sealed class ParserResources(ResourcePackManager downloads)
{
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

    private async ValueTask PrepareFileAsync(FilePin pin, CancellationToken token)
    {
        var target = Path.Combine(DirectoryPath, pin.AssemblyFile);
        if (pin.Entry is null)
        {
            await downloads.EnsureFileAsync(target, pin.DownloadUrl, pin.Sha256, pin.Size, token).ConfigureAwait(false);
            return;
        }

        if (ResourcePackManager.FileMatches(target, pin.Digest)) return;
        var archive = Path.Combine(DirectoryPath, pin.Name);
        await downloads.EnsureFileAsync(archive, pin.DownloadUrl, pin.Sha256, pin.Size, token).ConfigureAwait(false);
        var staging = target + ".tmp";
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var entry = zip.GetEntry(pin.Entry) ?? throw new InvalidDataException($"Missing {pin.Entry}.");
            entry.ExtractToFile(staging, overwrite: true);
            if (!ResourcePackManager.FileMatches(staging, pin.Digest))
                throw new InvalidDataException($"Invalid runtime assembly: {pin.AssemblyFile}.");
            token.ThrowIfCancellationRequested();
            File.Move(staging, target, overwrite: true);
        }
        finally { File.Delete(staging); }
    }

    internal static void VerifyHostFile(string source)
    {
        var name = Path.GetFileName(source);
        var pin = Files.Single(f => f.AssemblyFile == name);
        if (!ResourcePackManager.FileMatches(source, pin.Digest))
            throw new InvalidDataException($"解析器文件校验失败，无法启动扩展。{name}");
    }
}
