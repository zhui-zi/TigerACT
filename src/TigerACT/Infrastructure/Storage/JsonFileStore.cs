using System.Text.Json;

namespace TigerACT.Infrastructure.Storage;

public sealed class JsonFileStore
{
    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        DefaultBufferSize = 64 * 1024,
    };

    public async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // A reader can finish the old snapshot while a writer publishes its replacement.
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<T>(input, Format, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("Expected a non-null document.");
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    public Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken)
        => WriteAtomicAsync(path, value, Format, cancellationToken);

    internal static async Task WriteAtomicAsync<T>(string path, T value, JsonSerializerOptions? format,
        CancellationToken cancellationToken, string? stagingPath = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destination = Path.GetFullPath(path);
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var pending = stagingPath ?? Path.Combine(folder.FullName, Path.GetRandomFileName());
        var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.Asynchronous);

        try
        {
            await using (output.ConfigureAwait(false))
                await JsonSerializer.SerializeAsync(output, value, format, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pending, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(pending); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
