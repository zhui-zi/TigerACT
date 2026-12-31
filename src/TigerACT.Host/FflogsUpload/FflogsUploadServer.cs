using System.IO;
using System.IO.Pipes;
using System.Runtime.Loader;
using TigerACT.Protocol;
using Microsoft.ClearScript;

namespace TigerACT.Host.FflogsUpload;

// The --fflogs-upload mode of the Host executable (see FflogsUploadProtocol for why it exists).
internal static class FflogsUploadServer
{
    internal static async Task WatchParentAsync(int parentProcessId, bool parentStdin, CancellationTokenSource stop)
    {
        try
        {
            if (parentStdin)
            {
                // EOF also covers a game that exited before the helper started listening.
                await Task.Run(static () =>
                {
                    using var input = Console.OpenStandardInput();
                    input.CopyTo(Stream.Null, 128);
                }).ConfigureAwait(false);
            }
            else
            {
                using var parent = System.Diagnostics.Process.GetProcessById(parentProcessId);
                await parent.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A broken pipe or inaccessible parent cannot own an upload session.
        }
        finally
        {
            try { await stop.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        var pipeName = string.Empty;
        var cacheRoot = string.Empty;
        string? loopbackSite = null;
        var parentProcessId = 0;
        for (var index = 0; index + 1 < args.Length; index++)
        {
            if (args[index] == FflogsUploadProtocol.PipeArgument) pipeName = args[index + 1];
            else if (args[index] == FflogsUploadProtocol.CacheArgument) cacheRoot = args[index + 1];
            else if (args[index] == FflogsUploadProtocol.LoopbackSiteArgument) loopbackSite = args[index + 1];
            else if (args[index] == FflogsUploadProtocol.ParentArgument) _ = int.TryParse(args[index + 1], out parentProcessId);
        }

        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(cacheRoot) || parentProcessId <= 0)
        {
            Console.Error.WriteLine("Missing --pipe <name>, --cache-root <directory> or --parent <process id>.");
            return 2;
        }

        if (loopbackSite is not null &&
            !(Uri.TryCreate(loopbackSite, UriKind.Absolute, out var site) && site.IsLoopback && site.Scheme == "http"))
        {
            Console.Error.WriteLine("--loopback-site only accepts an http loopback address.");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        var stopping = stop.Token;
        var parent = WatchParentAsync(parentProcessId, false, stop);
        if (args.Contains(FflogsUploadProtocol.ParentStdinArgument))
            parent = Task.WhenAny(parent, WatchParentAsync(parentProcessId, true, stop));
        using var session = new FflogsUploadSession(Path.GetFullPath(cacheRoot), loopbackSite);
        UploadLog.Info($"FFLogs upload helper ready for process {parentProcessId}.");
        var requests = new List<Task>();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var pipe = HostPipe.Create(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances);
                try
                {
                    await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    if (!HostPipe.IsParent(pipe, parentProcessId))
                    {
                        pipe.Dispose();
                        continue;
                    }
                    requests.RemoveAll(task => task.IsCompletedSuccessfully);
                    requests.Add(Task.Run(() => ServeAsync(pipe, session, stopping)));
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(requests).ConfigureAwait(false);
        }
        await parent.ConfigureAwait(false);
        return 0;
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, FflogsUploadSession session, CancellationToken stopping)
    {
        await using var _ = pipe;
        try
        {
            var request = await FflogsUploadProtocol.ReadAsync<FflogsUploadRequest>(pipe, stopping).ConfigureAwait(false);
            if (request is null) return;

            using var call = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            // The game side closes its end when the player cancels.
            var watch = CancelOnDisconnectAsync(pipe, call);
            try
            {
                var response = await session.HandleAsync(request, call.Token).ConfigureAwait(false);
                await FflogsUploadProtocol.WriteAsync(pipe, response, stopping).ConfigureAwait(false);
            }
            finally
            {
                await call.CancelAsync().ConfigureAwait(false);
                await watch.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
        {
            // The caller went away mid-frame or sent garbage; nothing is left to answer.
        }
    }

    private static async Task CancelOnDisconnectAsync(Stream pipe, CancellationTokenSource call)
    {
        try
        {
            // The caller sends nothing after its request, so this read only returns when it
            // closes the pipe.
            var probe = new byte[1];
            await pipe.ReadAsync(probe, call.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
        }

        if (!call.IsCancellationRequested)
        {
            await call.CancelAsync().ConfigureAwait(false);
        }
    }
}

// A failure the game side words itself (see the codes in FflogsUploadProtocol).
internal sealed class FflogsUploadFailure(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

// Everything that outlives a single request: the signed-in client, the fights of the last
// "prepare" and a running live upload.
internal sealed class FflogsUploadSession : IDisposable
{
    private const string NativeLibraryName = "ClearScriptV8.win-x64.dll";

    private const long AutomaticMatchToleranceMs = 30_000;
    private const int MaximumEncounterLogCandidates = 3;

    private static readonly object EngineSync = new();
    private static bool engineConfigured;

    private readonly string cacheRoot;
    private readonly string? loopbackSite;
    private readonly object sync = new();

    // Sign-in, parsing and uploading share one FFLogs session, and a parse holds a V8 engine with
    // the whole log's state, so they run one at a time. Live upload has its own parser.
    private readonly SemaphoreSlim operation = new(1, 1);
    private FflogsUploadClient? client;
    private bool chineseSite;
    private IReadOnlyList<ParserEngine.FightUpload> prepared = [];
    private string preparedFileName = string.Empty;
    private string[] encounterFiles = [];
    private Guid liveSessionId;

    public FflogsUploadSession(string cacheRoot, string? loopbackSite)
    {
        this.cacheRoot = cacheRoot;
        this.loopbackSite = loopbackSite;
    }

    public async Task<FflogsUploadResponse> HandleAsync(FflogsUploadRequest request, CancellationToken cancellationToken)
    {
        try
        {
            switch (request.Operation)
            {
                case FflogsUploadProtocol.Status:
                    return Reply();
                case FflogsUploadProtocol.LiveStart:
                case FflogsUploadProtocol.LiveStop:
                case FflogsUploadProtocol.PrepareEncounter:
                case FflogsUploadProtocol.Login:
                case FflogsUploadProtocol.Logout:
                case FflogsUploadProtocol.Prepare:
                case FflogsUploadProtocol.DiscardPrepared:
                case FflogsUploadProtocol.UploadPrepared:
                case FflogsUploadProtocol.UploadLatest:
                case FflogsUploadProtocol.UploadEncounter:
                    await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        return await RunExclusiveAsync(request, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        operation.Release();
                    }
                default:
                    throw new FflogsUploadFailure(FflogsUploadProtocol.Failed, $"Unknown operation: {request.Operation}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FflogsUploadFailure failure)
        {
            return Reply() with { ErrorCode = failure.Code, ErrorMessage = failure.Message };
        }
        catch (Exception ex)
        {
            UploadLog.Error($"[{request.Operation}] failed", ex);
            return Reply() with { ErrorCode = FflogsUploadProtocol.Failed, ErrorMessage = ex.GetBaseException().Message };
        }
    }

    private async Task<FflogsUploadResponse> RunExclusiveAsync(FflogsUploadRequest request, CancellationToken cancellationToken)
    {
        switch (request.Operation)
        {
            case FflogsUploadProtocol.LiveStart:
                StartLive(request, cancellationToken);
                return Reply();
            case FflogsUploadProtocol.LiveStop:
                if ((request.LiveSessionId == Guid.Empty || request.LiveSessionId == liveSessionId) && Current() is { } live)
                {
                    await live.WaitForLiveLogAsync().ConfigureAwait(false);
                    if (live.IsLiveLogging)
                        throw new FflogsUploadFailure(FflogsUploadProtocol.Failed, "正在结束报告，请稍后检查同步状态。");
                }
                return Reply();
            case FflogsUploadProtocol.Login:
                await LoginAsync(request, cancellationToken).ConfigureAwait(false);
                return Reply();
            case FflogsUploadProtocol.Logout:
                Replace(null, false);
                return Reply();
            case FflogsUploadProtocol.DiscardPrepared:
                ClearPrepared();
                return Reply();
            case FflogsUploadProtocol.Prepare:
            {
                ClearPrepared();
                var current = RequireClient();
                ConfigureEngine(request.Engine);
                using var source = await SelectedNetworkLog.OpenAsync(
                    request.LogFilePath ?? LatestLog(request.LogDirectory), cancellationToken).ConfigureAwait(false);
                EnsureUploadableLog(source.FilePath, cancellationToken);
                var fights = await current.PrepareUploadsAsync(source.FilePath, RegionCode, cancellationToken).ConfigureAwait(false);
                lock (sync)
                {
                    prepared = fights;
                    encounterFiles = [];
                    preparedFileName = source.Name;
                }

                return Reply() with { Fights = Summarize(fights) };
            }
            case FflogsUploadProtocol.UploadPrepared:
            {
                var current = RequireClient();
                var options = RequireOptions(request);
                IReadOnlyList<ParserEngine.FightUpload> fights;
                string fileName;
                string[] files;
                lock (sync)
                {
                    fights = prepared;
                    files = encounterFiles;
                    fileName = preparedFileName;
                }

                var indices = (request.FightIndices ?? []).Distinct().Order().ToArray();
                if (indices.Any(index => index < 0 || index >= fights.Count) ||
                    (files.Length > 0 && indices.Length != 1))
                    throw new FflogsUploadFailure(FflogsUploadProtocol.NoFights, "请选择有效的战斗场次。");
                if (files.Length > 0) fileName = files[indices[0]];
                var selected = indices.Select(index => fights[index]).ToList();
                if (selected.Count == 0)
                    throw new FflogsUploadFailure(FflogsUploadProtocol.NoFights, "No prepared fight was selected.");
                var code = await current.UploadPreparedAsync(
                    fileName, selected, options.Region, options.Visibility, options.GuildId, options.Description,
                    cancellationToken).ConfigureAwait(false);
                ClearPrepared();
                return Reply() with { ReportCode = code, FightCount = selected.Count };
            }
            case FflogsUploadProtocol.UploadLatest:
            {
                var current = RequireClient();
                var options = RequireOptions(request);
                ConfigureEngine(request.Engine);
                var path = LatestLog(request.LogDirectory);
                EnsureUploadableLog(path, cancellationToken);
                var code = await current.UploadLogAsync(
                    path, options.Region, RegionCode, options.Visibility, options.GuildId, options.Description,
                    cancellationToken).ConfigureAwait(false);
                return Reply() with { ReportCode = code, FightCount = current.LastUploadFightCount };
            }
            default:
                return await MatchEncounterAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task LoginAsync(FflogsUploadRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
            throw new FflogsUploadFailure(FflogsUploadProtocol.LoginFailed, "E-mail and password are required.");

        var site = loopbackSite ?? (request.ChineseSite ? "https://cn.fflogs.com" : "https://www.fflogs.com");
        var next = new FflogsUploadClient(site, cacheRoot);
        try
        {
            if (!await next.LoginAsync(request.Email.Trim(), request.Password, cancellationToken).ConfigureAwait(false))
                throw new FflogsUploadFailure(FflogsUploadProtocol.LoginFailed, next.LastLoginError ?? "Sign-in was refused.");
        }
        catch
        {
            next.Dispose();
            throw;
        }

        Replace(next, request.ChineseSite);
    }

    private async Task<FflogsUploadResponse> MatchEncounterAsync(FflogsUploadRequest request, CancellationToken cancellationToken)
    {
        ClearPrepared();
        var current = RequireClient();
        ConfigureEngine(request.Engine);
        var directory = RequireDirectory(request.LogDirectory);
        var matches = new List<(ParserEngine.FightUpload Upload, string File)>();
        var start = request.EncounterStartUnixMs;
        var end = Math.Max(request.EncounterEndUnixMs, start);
        var candidates = Directory.GetFiles(directory, "Network_*.log")
            .Select(path => new FileInfo(path))
            // Check the earliest rotations that can still contain the pull.
            .Where(file => new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds() >= start)
            .OrderBy(file => file.LastWriteTimeUtc)
            .Take(MaximumEncounterLogCandidates)
            .ToList();
        var sawBlockedCandidate = false;
        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FflogsCaptureGuard.ContainsNonOpcodeCaptureMarker(file.FullName, failClosedOnError: true, cancellationToken))
            {
                sawBlockedCandidate = true;
                continue;
            }
            var fights = await current.PrepareUploadsAsync(file.FullName, RegionCode, cancellationToken).ConfigureAwait(false);
            foreach (var fight in fights)
            {
                var overlap = Math.Min(end, fight.FightEndTime) - Math.Max(start, fight.FirstEventTime);
                var shorter = Math.Min(end - start, fight.FightEndTime - fight.FirstEventTime);
                if (overlap > 0 && overlap >= shorter / 2) matches.Add((fight, file.Name));
            }
        }

        if (matches.Count > 0 && request.Operation == FflogsUploadProtocol.PrepareEncounter)
        {
            var ordered = matches.OrderBy(item => Math.Abs(item.Upload.FightEndTime - end)).ToArray();
            lock (sync)
            {
                prepared = ordered.Select(item => item.Upload).ToArray();
                encounterFiles = ordered.Select(item => item.File).ToArray();
                return Reply() with { Fights = Summarize(prepared, encounterFiles) };
            }
        }

        if (matches.Count == 1 && Math.Abs(matches[0].Upload.FirstEventTime - start) <= AutomaticMatchToleranceMs &&
            Math.Abs(matches[0].Upload.FightEndTime - end) <= AutomaticMatchToleranceMs)
        {
            var (match, file) = matches[0];
            var options = RequireOptions(request);
            var code = await current.UploadPreparedAsync(file, [match], options.Region, options.Visibility,
                options.GuildId, options.Description, cancellationToken).ConfigureAwait(false);
            return Reply() with { ReportCode = code, FightCount = 1 };
        }

        if (matches.Count == 0 && sawBlockedCandidate)
        {
            throw new FflogsUploadFailure(
                FflogsUploadProtocol.UnsupportedCapture,
                FflogsCaptureGuard.UnsupportedCaptureReason);
        }

        throw new FflogsUploadFailure(FflogsUploadProtocol.NoMatch, "No matching fight was found in the saved Network logs.");
    }

    private void StartLive(FflogsUploadRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = RequireClient();
        var options = RequireOptions(request);
        ConfigureEngine(request.Engine);
        var directory = RequireDirectory(request.LogDirectory);
        if (Directory.GetFiles(directory, "Network_*.log").Length == 0)
            throw new FflogsUploadFailure(FflogsUploadProtocol.NoLog, "No Network log file was found.");
        if (current.IsLiveLogging) throw new FflogsUploadFailure(FflogsUploadProtocol.Failed, "已有实时上传正在运行。");
        EnsureUploadableLog(LatestLog(directory), token);
        token.ThrowIfCancellationRequested();
        liveSessionId = request.LiveSessionId;
        current.StartLiveLog(directory, options.Region, RegionCode, options.Visibility, options.GuildId,
            options.Description, options.IncludePreviousFights);
        if (token.IsCancellationRequested)
        {
            current.StopLiveLog();
            token.ThrowIfCancellationRequested();
        }
    }

    private static void EnsureUploadableLog(string path, CancellationToken token)
    {
        if (FflogsCaptureGuard.ContainsNonOpcodeCaptureMarker(path, failClosedOnError: true, token))
        {
            throw new FflogsUploadFailure(
                FflogsUploadProtocol.UnsupportedCapture,
                FflogsCaptureGuard.UnsupportedCaptureReason);
        }
    }

    // The parser's own region switch; the report's server region comes from the options.
    private string RegionCode
    {
        get
        {
            lock (sync) return chineseSite ? "CN" : "NA";
        }
    }

    private FflogsUploadClient? Current()
    {
        lock (sync) return client;
    }

    private FflogsUploadClient RequireClient()
        => Current() is { IsLoggedIn: true } current
            ? current
            : throw new FflogsUploadFailure(FflogsUploadProtocol.NotLoggedIn, "Sign in to FFLogs first.");

    private static FflogsUploadOptions RequireOptions(FflogsUploadRequest request)
        => request.Options ?? throw new FflogsUploadFailure(FflogsUploadProtocol.Failed, "Upload options are missing.");

    private static string RequireDirectory(string? directory)
        => !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)
            ? directory
            : throw new FflogsUploadFailure(FflogsUploadProtocol.NoLog, "The Network log directory does not exist.");

    private static string LatestLog(string? directory)
    {
        var path = LogFileHelper.GetLatestLogFileFromPath(RequireDirectory(directory));
        return File.Exists(path)
            ? path
            : throw new FflogsUploadFailure(FflogsUploadProtocol.NoLog, "No Network log file was found.");
    }

    private static IReadOnlyList<FflogsUploadFight> Summarize(IReadOnlyList<ParserEngine.FightUpload> fights, string[]? files = null)
        => fights.Select((fight, index) => new FflogsUploadFight(index, fight.Fight.Name, fight.FightEndTime,
            fight.FirstEventTime, files?[index])).ToArray();

    // Swapping the client ends the previous session: its live upload stops and its report is
    // closed before the new account takes over.
    private void Replace(FflogsUploadClient? next, bool chinese)
    {
        FflogsUploadClient? previous;
        lock (sync)
        {
            previous = client;
            client = next;
            chineseSite = chinese;
            prepared = [];
            preparedFileName = string.Empty;
            encounterFiles = [];
        }

        previous?.Dispose();
    }

    private void ClearPrepared()
    {
        lock (sync)
        {
            prepared = [];
            preparedFileName = string.Empty;
            encounterFiles = [];
        }
    }

    private FflogsUploadResponse Reply()
    {
        FflogsUploadClient? current;
        bool chinese;
        lock (sync)
        {
            current = client;
            chinese = chineseSite;
        }

        if (current is not { IsLoggedIn: true })
            return new FflogsUploadResponse(new FflogsUploadStatus(false, chinese, string.Empty, [], false, 0, null, null));
        var guilds = current.Guilds.Select(guild => new FflogsUploadGuild(guild.Id, guild.Name)).ToArray();
        return new FflogsUploadResponse(new FflogsUploadStatus(
            true,
            chinese,
            current.Username ?? string.Empty,
            guilds,
            current.IsLiveLogging,
            current.LiveFightCount,
            current.LiveReportCode,
            current.LiveError));
    }

    // The Host ships only ClearScript's managed bindings. The native V8 library and its ICU data
    // are fetched and verified by the game side and passed in by path, once per process.
    private static void ConfigureEngine(FflogsUploadEngine? engine)
    {
        lock (EngineSync)
        {
            if (engineConfigured) return;
            if (engine is null ||
                !File.Exists(Path.Combine(engine.NativeDirectory, NativeLibraryName)) ||
                !File.Exists(engine.IcuDataAssembly))
            {
                throw new FflogsUploadFailure(FflogsUploadProtocol.EngineUnavailable, "The V8 parser engine files are missing.");
            }

            HostSettings.AuxiliarySearchPath = Path.GetFullPath(engine.NativeDirectory);
            var icuData = Path.GetFullPath(engine.IcuDataAssembly);
            AssemblyLoadContext.Default.Resolving += (context, name) =>
                string.Equals(name.Name, "ClearScript.V8.ICUData", StringComparison.OrdinalIgnoreCase)
                    ? context.LoadFromAssemblyPath(icuData)
                    : null;
            engineConfigured = true;
        }
    }

    public void Dispose()
    {
        Replace(null, false);
        operation.Dispose();
    }
}
