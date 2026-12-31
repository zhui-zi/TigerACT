using System.IO.Compression;
using System.Net;
using Newtonsoft.Json;
using TigerACT.ActRuntime;
using TigerACT.Protocol;
using TigerACT.Audio;
using TigerACT.Compatibility.PluginHost;
using TigerACT.Fflogs;
using TigerACT.Fflogs.Upload;
using TigerACT.Host.FflogsUpload;
using TigerACT.Infrastructure.Resources;
using TigerACT.Infrastructure.Storage;
using TigerACT.Plugin;

namespace TigerACT.UnitTests.Fflogs;

[Trait("Group", "runtime")]
public sealed class UploadBoundaryTests
{
    [Theory]
    [InlineData("archive.log")]
    [InlineData("archive.zip")]
    public async Task FallbackCaptureOnlyBlocksCurrentLog(string file)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var service = new FflogsUploadService(null, () => null, Path.Combine(root, "unused"), root,
            (_, _) => throw new InvalidOperationException("Synthetic engine failure"),
            getCaptureStatus: () => new ParserCaptureStatus(ParserCaptureMode.Auto,
                ParserCaptureBackend.ClientHookAutoFallback, "test", false, ["ActionEffect"], [], "fallback"));
        var token = TestContext.Current.CancellationToken;
        var latest = await Assert.ThrowsAsync<FflogsUploadException>(() => service.PrepareAsync(root, token));
        Assert.Equal(FflogsUploadProtocol.UnsupportedCapture, latest.Code);
        var picked = await Assert.ThrowsAsync<FflogsUploadException>(() => service.PrepareFileAsync(file, token));
        Assert.Equal(FflogsUploadProtocol.EngineUnavailable, picked.Code);
        Assert.Equal(0, service.HelperProcessId);
    }
    [Fact]
    public void LegacySecretMigratesWithoutPlaintextAndCanBeCleared()
    {
        const string fixture = """{"Fflogs":{"ClientSecret":"synthetic-marker"}}""";
        var config = JsonConvert.DeserializeObject<PluginConfiguration>(fixture)!;
        Assert.True(config.Fflogs.RequiresMigration);
        var saved = JsonConvert.SerializeObject(config);
        Assert.DoesNotContain("synthetic-marker", saved);
        Assert.DoesNotContain("\"ClientSecret\"", saved);
        var restored = JsonConvert.DeserializeObject<PluginConfiguration>(saved)!.Fflogs;
        Assert.False(restored.RequiresMigration);
        Assert.Equal("synthetic-marker", restored.Snapshot().ClientSecret);
        restored.ClientSecret = "";
        Assert.Empty(restored.ProtectedClientSecret);
    }

    [Theory]
    [InlineData("https://WWW.fflogs.com/path", true)]
    [InlineData("https://cn.fflogs.com/", false)]
    [InlineData("http://www.fflogs.com/", false)]
    [InlineData("https://www.fflogs.com:444/", false)]
    public async Task TokenIsBoundToOrigin(string url, bool expected)
    {
        var origin = new Uri("https://www.fflogs.com");
        var cookies = new CookieContainer();
        cookies.Add(origin, new Cookie("XSRF-TOKEN", "fixture"));
        using var client = new HttpClient(new XsrfDelegatingHandler(cookies, origin, new Sink()));
        client.DefaultRequestHeaders.Add("X-XSRF-TOKEN", "old");
        using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(expected, response.IsSuccessStatusCode);
    }

    private sealed class Sink : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(request.Headers.Contains("X-XSRF-TOKEN")
                ? HttpStatusCode.OK : HttpStatusCode.Forbidden));
    }

    [Theory]
    [InlineData("https://www.fflogs.com/assets/parser.js", true)]
    [InlineData("https://assets.rpglogs.com/parser.js", true)]
    [InlineData("http://www.fflogs.com/parser.js", false)]
    [InlineData("https://www.fflogs.com.invalid/parser.js", false)]
    [InlineData("file:///parser.js", false)]
    public void ParserUrlIsRestricted(string script, bool expected)
        => Assert.Equal(expected, ParserEngine.AllowedScript(new("https://www.fflogs.com"), new(script)));

    [Fact]
    public void TooManyRequestsHonorsServerDelay()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(42));
        var error = FflogsUploadClient.UploadError(response);
        Assert.Equal(TimeSpan.FromSeconds(42), FflogsUploadClient.RetryDelay(error, 1));
    }

    [Fact]
    public async Task RetryHandlesTimeoutButStopsOnRejectedRequests()
    {
        var count = 0;
        var token = TestContext.Current.CancellationToken;
        await FflogsUploadClient.WithRetryAsync(() => ++count == 1 ? throw new TaskCanceledException() : Task.CompletedTask, token);
        Assert.Equal(2, count);
        foreach (var code in new[] { 400, 401, 403, 404, 422 })
        {
            count = 0;
            await Assert.ThrowsAsync<HttpRequestException>(() => FflogsUploadClient.WithRetryAsync(() =>
            {
                count++;
                throw new HttpRequestException(null, null, (HttpStatusCode)code);
            }, token));
            Assert.Equal(1, count);
        }
    }

    [Theory]
    [InlineData("cactbotself")]
    [InlineData("SilverDasher")]
    [InlineData("postnamazu")]
    [InlineData("triggernometry")]
    [InlineData("simulant")]
    public async Task ManualZipRejectsReservedIdentity(string id)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new PluginPaths(root.FullName);
            var zip = Path.Combine(root.FullName, "fixture.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry(ActPluginManifest.FileName).Open()))
                writer.Write(JsonConvert.SerializeObject(new { Id = id }));
            var config = new PluginConfiguration();
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => ExtensionPolicy.ImportManualAsync(
                config, new(paths), zip, TestContext.Current.CancellationToken));
            Assert.Contains("保留", error.Message);
            Assert.Empty(config.ManualActPluginIds);
            Assert.Empty(config.ActPluginPermissions);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ExpandedBudgetIsSharedAndDeletesPartialOutput()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var bytes = new MemoryStream();
            using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            using (var stream = archive.CreateEntry("sample").Open()) stream.Write(new byte[80000]);
            using var input = new ZipArchive(bytes, ZipArchiveMode.Read);
            var entry = Assert.Single(input.Entries);
            var budget = new ArchiveBudget(150000);
            budget.Extract(entry, Path.Combine(root.FullName, "first"), TestContext.Current.CancellationToken);
            var second = Path.Combine(root.FullName, "second");
            Assert.Throws<InvalidDataException>(() => budget.Extract(entry, second, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(second));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DiskCacheIsBoundedAndClearRemovesScratchFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            for (var i = 0; i < 260; i++) File.WriteAllBytes(Path.Combine(root.FullName, $"{i}.mp3"), [1]);
            NativeEdgeTtsSynthesizer.TrimDiskCache(root.FullName);
            Assert.Equal(256, root.GetFiles().Length);
            File.WriteAllBytes(Path.Combine(root.FullName, "partial.tmp"), [1]);
            using var engine = new NativeEdgeTtsSynthesizer(root.FullName);
            engine.ClearCache();
            Assert.Empty(root.GetFiles());
        }
        finally { root.Delete(true); }
    }
}
