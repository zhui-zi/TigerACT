using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using TigerACT.Infrastructure.Logging;
using TigerACT.Infrastructure.Resources;
using TigerACT.Plugin;

internal static class RuntimeDownloadTests
{
    private sealed class Transport : HttpMessageHandler
    {
        internal readonly Queue<(long? Start, HttpResponseMessage Response)> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = Requests.Dequeue();
            if (request.Headers.Range?.Ranges.Single().From != expected.Start)
                throw new Exception("Wrong resume offset");
            return Task.FromResult(expected.Response);
        }
    }

    private sealed class Monitor : IProgress<ResourcePackDownloadProgress>
    {
        public readonly List<ResourcePackDownloadProgress> Updates = [];
        public void Report(ResourcePackDownloadProgress value) => Updates.Add(value);
    }

    internal static async Task RunAsync(string root, PluginLogger logger)
    {
        var folder = Path.Combine(root, "runtime-assets");
        var transport = new Transport();
        using var client = new HttpClient(transport);
        using var downloads = new ResourcePackManager(TestPaths.Package, folder, logger, client);
        var path = Path.Combine(folder, "sample.dll");
        var data = "Downloaded content"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(data));
        var monitor = new Monitor();
        Task Ensure(CancellationToken token = default) =>
            downloads.EnsureFileAsync(path, "https://example.invalid/sample.dll", hash, data.Length, token, monitor);
        void Send(long? start, byte[] bytes, int? range = null)
        {
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(bytes)
            };
            if (range.HasValue)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.Value, data.Length - 1, data.Length);
            transport.Requests.Enqueue((start, response));
        }

        File.WriteAllBytes(path + ".part", data[..3]);
        Send(3, data[3..], 3);
        await Ensure();
        if (monitor.Updates.First() != new ResourcePackDownloadProgress(3, data.Length, DownloadPhase.Connecting) ||
            monitor.Updates.Last() != new ResourcePackDownloadProgress(data.Length, data.Length, DownloadPhase.Verifying) ||
            !monitor.Updates.Any(p => p.Phase == DownloadPhase.Downloading && p.Percent == 100))
            throw new Exception("Missing resumed download progress");
        monitor.Updates.Clear();
        await Ensure();
        if (monitor.Updates.Count != 0) throw new Exception("A cache hit reported a transfer");
        if (!File.ReadAllBytes(path).SequenceEqual(data)) throw new Exception("Invalid resumed file");
        File.WriteAllText(path, "old");
        File.WriteAllBytes(path + ".part", data[..4]);
        Send(4, data[1..], 1);
        Send(null, data);
        await Ensure();
        if (!monitor.Updates.Any(p => p.Phase == DownloadPhase.Retrying)) throw new Exception("Missing retry progress");
        var operation = new ExtensionOperation();
        operation.TrackFile(0, 200).Report(new(150, 150));
        if (operation.Status.Transfer?.Percent != 75) throw new Exception("Missing translation weight");
        operation.TrackFile(150, 200).Report(new(10, 50));
        if (operation.Status.Transfer?.Percent != 80) throw new Exception("Progress reset on translation");
        Console.WriteLine("PASS  Download phases, retry, resume offset, cache hits and translation progress");
        if (!File.ReadAllBytes(path).SequenceEqual(data)) throw new Exception("Range recovery failed");
        File.WriteAllText(path, "old");
        Send(null, new byte[data.Length + 1]);
        Send(null, new byte[data.Length]);
        try { await Ensure(); throw new Exception("Invalid response accepted"); }
        catch (IOException ex) when (ex.InnerException is InvalidDataException) { }
        if (File.ReadAllText(path) != "old" || File.Exists(path + ".part"))
            throw new Exception("Bad download changed an installed component");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await Ensure(cancelled.Token); throw new Exception("Cancelled download started"); }
        catch (OperationCanceledException) { }
        File.WriteAllBytes(path + ".part", data[..4]);
        Send(4, data);
        await Ensure();
        if (transport.Requests.Count > 0 || !File.ReadAllBytes(path).SequenceEqual(data))
            throw new Exception("Full response after resume failed");
        Console.WriteLine("PASS  Download resume, range recovery, size and digest rejection, cancellation and atomic repair");
        await ParserPackageAsync(folder, logger);
    }

    private sealed class NuGetTransport : HttpMessageHandler
    {
        internal readonly List<string> Requests = [];
        internal byte[] Response = [];
        internal CancellationTokenSource? Cancel;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            Cancel?.Cancel();
            token.ThrowIfCancellationRequested();
            if (request.RequestUri.Host == "api.nuget.org") throw new TaskCanceledException("Request timed out");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Response) });
        }
    }

    private static async Task ParserPackageAsync(string root, PluginLogger logger)
    {
        const string name = "sample.1.2.3.nupkg";
        const string relative = "sample/1.2.3/" + name;
        const string primary = "https://api.nuget.org/v3-flatcontainer/" + relative;
        const string cdn = "https://globalcdn.nuget.org/packages/" + name;
        const string entry = "lib/net10.0/sample.dll";
        var data = "Parser assembly"u8.ToArray();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var stream = zip.CreateEntry(entry).Open()) stream.Write(data);
        var bytes = buffer.ToArray();
        static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
        var pin = new ParserResources.FilePin(name, primary, Hash(bytes), bytes.Length, entry, Hash(data));
        var transport = new NuGetTransport { Response = bytes };
        using var client = new HttpClient(transport);
        using var downloads = new ResourcePackManager(TestPaths.Package, root, logger, client);
        var content = Path.Combine(root, "mirror-check");
        Directory.CreateDirectory(Path.Combine(content, "net10.0"));
        File.WriteAllBytes(Path.Combine(content, "net10.0", "sample.dll"), data);
        var resource = new ResourcePackEntry("sample", "1.2.3", name, bytes.Length, Hash(bytes),
            "lib", ResourcePackManager.ComputeDirectoryHash(content), [primary, cdn]);
        var installed = await downloads.ResolvePinnedAsync(resource, default);
        if (!transport.Requests.SequenceEqual([primary, cdn]) ||
            !ResourcePackManager.FileMatches(Path.Combine(installed, "net10.0", "sample.dll"), Hash(data)))
            throw new Exception("Resource pack did not switch to a verified mirror after the first timeout");
        transport.Requests.Clear();

        var packages = Path.Combine(root, "packages");
        var parser = new ParserResources(downloads, packages);
        Directory.CreateDirectory(parser.DirectoryPath);
        var target = Path.Combine(parser.DirectoryPath, pin.AssemblyFile);
        var archive = Path.Combine(parser.DirectoryPath, name);

        await parser.PrepareFileAsync(pin, default);
        if (!transport.Requests.SequenceEqual([primary, cdn]) || !ResourcePackManager.FileMatches(target, pin.Digest))
            throw new Exception("Parser did not recover from a NuGet timeout");
        File.Delete(target);
        File.Delete(archive);
        transport.Requests.Clear();
        var cached = Path.Combine(packages, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        File.WriteAllBytes(cached, bytes);
        await parser.PrepareFileAsync(pin, default);
        if (transport.Requests.Count != 0 || !ResourcePackManager.FileMatches(target, pin.Digest))
            throw new Exception("Verified NuGet package was not reused offline");

        File.WriteAllText(target, "old");
        transport.Response = new byte[bytes.Length];
        File.WriteAllBytes(cached, transport.Response);
        try { await parser.PrepareFileAsync(pin, default); throw new Exception("Corrupt parser accepted"); }
        catch (IOException ex) when (ex.InnerException is InvalidDataException) { }
        if (!transport.Requests.SequenceEqual([primary, cdn]) || File.Exists(archive) || File.ReadAllText(target) != "old")
            throw new Exception("Corrupt cache or CDN response changed the parser");
        transport.Requests.Clear();
        using var cancel = new CancellationTokenSource();
        transport.Cancel = cancel;
        try { await parser.PrepareFileAsync(pin, cancel.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (!transport.Requests.SequenceEqual([primary])) throw new Exception("Cancelled request reached the CDN");
        Console.WriteLine("PASS  Parser NuGet timeout recovery, offline cache, digest checks and cancellation");
    }
}
