using System.IO;
using System.IO.Compression;
using TigerACT.Protocol;

namespace TigerACT.Host.FflogsUpload;

internal sealed class SelectedNetworkLog(string path, string name, FileStream? scratch = null) : IDisposable
{
    public string FilePath { get; } = path;
    public string Name { get; } = name;

    public static async Task<SelectedNetworkLog> OpenAsync(string path, CancellationToken token)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FflogsUploadFailure(FflogsUploadProtocol.NoLog, "Log not found.");
        if (string.Equals(Path.GetExtension(full), ".log", StringComparison.OrdinalIgnoreCase))
            return new(full, Path.GetFileName(full));
        if (!string.Equals(Path.GetExtension(full), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 ACT 日志或 ZIP 归档。");

        using var archive = ZipFile.OpenRead(full);
        var entries = archive.Entries.Where(e => e.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (entries.Length != 1) throw new InvalidDataException("ZIP 中应包含一份 ACT 日志。");

        // Both parser passes read the same bytes, including all capture markers.
        var entry = entries[0];
        const long limit = 2L << 30;
        if (entry.Length > limit) throw new InvalidDataException("压缩日志超过 2 GiB。");
        var temp = Path.Combine(Path.GetTempPath(), $"TigerACT-{Guid.NewGuid():N}.log");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await using var input = entry.Open();
            var buffer = new byte[65536];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                total += count;
                if (total > limit || total > entry.Length) throw new InvalidDataException("压缩日志内容超出声明大小。");
                await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }
            if (total != entry.Length) throw new InvalidDataException("压缩日志不完整。");
            await file.FlushAsync(token).ConfigureAwait(false);
            return new(temp, Path.GetFileName(entry.Name), file);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void Dispose() => scratch?.Dispose();
}
