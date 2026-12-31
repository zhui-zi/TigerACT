using System.IO.Compression;

namespace TigerACT.Infrastructure.Resources;

internal sealed class ArchiveBudget(long remaining)
{
    private readonly byte[] buffer = new byte[65536];

    internal void Extract(ZipArchiveEntry entry, string path, CancellationToken token = default)
    {
        using var input = entry.Open();
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output)
            {
                long total = 0;
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    total += count;
                    if (count > remaining || total > entry.Length) throw new InvalidDataException("解压内容超过大小限制。");
                    remaining -= count;
                    output.Write(buffer, 0, count);
                }
                if (total != entry.Length) throw new InvalidDataException("压缩文件内容不完整。");
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
