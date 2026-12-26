using System.IO.Compression;
using System.Text;

namespace TigerACT.ActRuntime;

internal sealed class NetworkLogReader : IDisposable
{
    private readonly FileStream file;
    private readonly ZipArchive? archive;
    private readonly StreamReader reader;

    internal NetworkLogReader(string path)
    {
        file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.SequentialScan);
        try
        {
            Stream content = file;
            if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                archive = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                var entries = archive.Entries.Where(entry => entry.Name.EndsWith(".log",
                    StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (entries.Length != 1)
                    throw new InvalidDataException("请选择包含单个 ACT 日志的 ZIP 文件。");
                content = entries[0].Open();
            }
            reader = new StreamReader(content, Encoding.UTF8, true, 65536);
        }
        catch
        {
            archive?.Dispose();
            file.Dispose();
            throw;
        }
    }

    internal long Position => file.Position;

    internal string? ReadLine() => reader.ReadLine();

    public void Dispose()
    {
        reader.Dispose();
        archive?.Dispose();
        file.Dispose();
    }
}
