using System.Text.Json;
using TigerACT.Infrastructure.Storage;

namespace TigerACT.UnitTests.Configuration;

[Trait("Group", "profile")]
public sealed class StorageTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("TigerACT-storage-");
    private readonly JsonFileStore store = new();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public void CustomExtensionFolderDoesNotRelocateProfileData()
    {
        var profile = Path.Combine(root.FullName, "profile");
        var paths = new PluginPaths(profile, " ");
        Assert.Equal(Path.Combine(profile, "act-plugins"), paths.ActPluginDirectory);
        var extensions = Path.Combine(root.FullName, "plugins");
        paths.SetActPluginDirectory(extensions);
        paths.EnsureCreated();
        Assert.True(Directory.Exists(extensions));
        Assert.False(Directory.Exists(Path.Combine(profile, "act-plugins")));
        Assert.True(Directory.Exists(Path.Combine(profile, "logs", "encounters")));
        Assert.True(Directory.Exists(Path.Combine(profile, "logs", "ffxiv")));
        Assert.Equal(Path.Combine(profile, "encounters.json"), paths.HistoryFile);
        Assert.Equal(Path.Combine(profile, "progression.json"), paths.ProgressionFile);
        Assert.Equal(Path.Combine(profile, "fflogs-estimates.json"), paths.FflogsCacheFile);
        Assert.Equal(Path.Combine(profile, "fflogs-upload.dat"), paths.FflogsUploadCredentialFile);
        Assert.False(Directory.Exists(paths.FflogsParserCacheDirectory));
    }

    [Fact]
    public async Task FailedAndCanceledWritesLeaveOnlyTheLastCompleteDocument()
    {
        var file = Path.Combine(root.FullName, "data", "history.json");
        Assert.Null(await store.ReadAsync<string[]>(file, Token));
        await store.WriteAsync(file, new[] { "既有记录" }, Token);
        var original = await File.ReadAllBytesAsync(file, Token);

        await Assert.ThrowsAsync<NotSupportedException>(() => store.WriteAsync(file, typeof(int), Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.WriteAsync(file, Array.Empty<string>(), new CancellationToken(canceled: true)));
        Assert.Equal(original, await File.ReadAllBytesAsync(file, Token));
        Assert.Equal(file, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!)));
        Assert.Equal("既有记录", Assert.Single((await store.ReadAsync<string[]>(file, Token))!));
    }

    [Fact]
    public async Task InvalidHistoryIsDistinctFromMissingHistory()
    {
        var file = Path.Combine(root.FullName, "encounters.json");
        await File.WriteAllTextAsync(file, "[{", Token);
        await Assert.ThrowsAsync<JsonException>(() => store.ReadAsync<int[]>(file, Token));
    }
}
