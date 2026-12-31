// Ported from ACTLogsUploader (MIT), whose sources are not
// nullable-annotated. The request flow is kept the way upstream tested it against the live
// service, which also keeps later upstream fixes easy to carry over.
#nullable disable

using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;


namespace TigerACT.Host.FflogsUpload
{
    public sealed class FightData
    {
        public string Name = string.Empty;
        public long StartTime;
        public long EndTime;
        public string EventsString = string.Empty;
        public int EventCount;
        public int LogVersion = 72;
        public int GameVersion = 1;
    }

    public sealed class GuildInfo
    {
        public string Id = string.Empty;
        public string Name = string.Empty;
    }

    // FF Logs desktop-client transport: login, session cookie + XSRF, create-report,
    // ZIP master-table + segment uploads, terminate.
    public sealed class FflogsUploadClient : IDisposable
    {
        // The server gates report creation on client version, rejecting old ones with a 400 that
        // points users to the Archon App. Match the upload-only Archon App Lite release.
        private const string CLIENT_VERSION = "9.5.0";
        private const int MaxRetries = 3;

        // Ending a report is cleanup: it must still go out after the caller cancelled, but it
        // may not hold the helper forever when the site stopped answering.
        private static readonly TimeSpan TerminateTimeout = TimeSpan.FromSeconds(30);

        private readonly string _baseUrl;
        private readonly string _cacheDirectory;
        private readonly CookieContainer _cookies;
        private readonly ParserEngine _parser;

        public HttpClient HttpClient { get; }
        public bool IsLoggedIn { get; private set; }
        public string Username { get; private set; }
        public List<GuildInfo> Guilds { get; } = new List<GuildInfo>();

        public string LastLoginError { get; private set; }

        // Fights in the last whole-log upload; the interface shows it next to the report.
        public int LastUploadFightCount { get; private set; }

        // The status request reads these from another thread while the live task writes them.
        private volatile bool _isLiveLogging;
        private int _liveFightCount;
        private volatile string _liveReportCode;
        private volatile string _liveError;

        public bool IsLiveLogging => _isLiveLogging;
        public int LiveFightCount => Volatile.Read(ref _liveFightCount);
        public string LiveReportCode => _liveReportCode;
        public string LiveError => _liveError;
        private CancellationTokenSource _liveLogCts;
        private Task _liveLogTask;

        public FflogsUploadClient(string baseUrl, string cacheDirectory)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _cacheDirectory = cacheDirectory;
            _cookies = new CookieContainer();
            var inner = new HttpClientHandler
            {
                CookieContainer = _cookies,
                AllowAutoRedirect = false,
                UseCookies = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            var xsrf = new XsrfDelegatingHandler(_cookies, new Uri(_baseUrl), inner);
            HttpClient = new HttpClient(xsrf) { BaseAddress = new Uri(_baseUrl) };

            HttpClient.DefaultRequestHeaders.Add("User-Agent",
                $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) FFLogsUploader/{CLIENT_VERSION} Chrome/138.0.7204.251 Electron/37.7.0 Safari/537.36");
            HttpClient.DefaultRequestHeaders.Add("Accept", "*/*");
            HttpClient.DefaultRequestHeaders.Add("Accept-Language", "en-US");
            HttpClient.DefaultRequestHeaders.Add("sec-ch-ua", "\"Not)A;Brand\";v=\"8\", \"Chromium\";v=\"138\"");
            HttpClient.DefaultRequestHeaders.Add("sec-ch-ua-mobile", "?0");
            HttpClient.DefaultRequestHeaders.Add("sec-ch-ua-platform", "\"Windows\"");
            HttpClient.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
            HttpClient.DefaultRequestHeaders.Add("Sec-Fetch-Mode", "cors");
            HttpClient.DefaultRequestHeaders.Add("Sec-Fetch-Dest", "empty");

            _parser = new ParserEngine(HttpClient, _baseUrl, _cacheDirectory);
        }

        public async Task<bool> LoginAsync(string email, string password, CancellationToken cancellationToken = default)
        {
            IsLoggedIn = false;
            LastLoginError = null;
            try
            {
                UploadLog.Info("[Login] Starting login...");
                var payload = new Dictionary<string, string>
                {
                    ["email"] = email,
                    ["password"] = password,
                    ["version"] = CLIENT_VERSION,
                    ["clientTime"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                };
                using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var response = await HttpClient.PostAsync("/desktop-client/log-in", content, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    // The body can repeat the address that was typed, so only the status is logged.
                    UploadLog.Error($"[Login] Failed: HTTP {(int)response.StatusCode}");
                    LastLoginError = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.UnprocessableEntity
                        ? "Invalid credentials." : $"Sign-in failed (HTTP {(int)response.StatusCode}).";
                    return false;
                }

                try
                {
                    var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using (var doc = JsonDocument.Parse(responseBody))
                    {
                        var user = doc.RootElement.GetProperty("user");
                        Username = user.GetProperty("userName").GetString();
                        Guilds.Clear();
                        if (user.TryGetProperty("guilds", out var guildsArray))
                        {
                            foreach (var guild in guildsArray.EnumerateArray())
                            {
                                Guilds.Add(new GuildInfo
                                {
                                    Id = guild.GetProperty("id").GetInt32().ToString(),
                                    Name = guild.TryGetProperty("name", out var gn) ? gn.GetString() ?? "Unknown" : "Unknown",
                                });
                            }
                        }
                        if (string.IsNullOrWhiteSpace(Username)) throw new JsonException();
                    }
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    LastLoginError = "Invalid sign-in response.";
                    return false;
                }

                using var tokenResponse = await HttpClient.PostAsync("/desktop-client/token", null, cancellationToken).ConfigureAwait(false);
                // FF Logs CN labels valid token responses as text/html. Check the body for markup.
                if (tokenResponse.StatusCode != HttpStatusCode.OK ||
                    await IsHtmlAsync(tokenResponse, cancellationToken).ConfigureAwait(false) ||
                    string.IsNullOrWhiteSpace(_cookies.GetCookies(HttpClient.BaseAddress)["XSRF-TOKEN"]?.Value))
                {
                    LastLoginError = $"Session validation failed (HTTP {(int)tokenResponse.StatusCode}).";
                    return false;
                }

                IsLoggedIn = true;
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                UploadLog.Error("[Login] Login failed", ex);
                LastLoginError = $"Sign-in failed ({ex.GetType().Name}).";
                return false;
            }
        }

        public async Task<string> CreateReportAsync(string filename, string description, int visibility,
            int serverOrRegion, string guildId, int parserVersion, int logMode,
            CancellationToken cancellationToken = default)
        {
            if (parserVersion <= 0)
                throw new Exception("Parser version is unavailable.");

            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var payload = new Dictionary<string, object>
            {
                ["clientVersion"] = CLIENT_VERSION,
                ["parserVersion"] = parserVersion,
                ["startTime"] = ts,
                ["endTime"] = ts,
                ["guildId"] = string.IsNullOrEmpty(guildId) ? null : (object)int.Parse(guildId),
                ["fileName"] = Path.GetFileName(filename),
                ["serverOrRegion"] = serverOrRegion,
                ["visibility"] = visibility,
                ["reportTagId"] = null,
                ["description"] = description,
                ["logMode"] = logMode,
            };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await HttpClient.PostAsync("/desktop-client/create-report", content, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw UploadError(response);

            string code;
            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                code = doc.RootElement.ValueKind == JsonValueKind.String
                    ? doc.RootElement.GetString() : doc.RootElement.GetProperty("code").GetString();
            }
            catch (JsonException)
            {
                code = responseBody.Trim();
            }

            if (string.IsNullOrWhiteSpace(code) || code.Length > 128 ||
                !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException("Invalid report code.");
            UploadLog.Info("[CreateReport] Report created");
            return code;
        }

        // Parse a log into its fight list without creating a report (for the fight picker).
        public Task<List<ParserEngine.FightUpload>> PrepareUploadsAsync(string logPath, string regionCode,
            CancellationToken cancellationToken = default)
            => _parser.ProcessLogAsync(logPath, "0000000000", regionCode, cancellationToken);

        // Create a report, upload the given fights, terminate. Segment ids are renumbered 1..N.
        public async Task<string> UploadPreparedAsync(string fileName, IList<ParserEngine.FightUpload> uploads,
            int serverOrRegion, int visibility, string guildId, string description,
            CancellationToken cancellationToken = default)
        {
            if (uploads == null || uploads.Count == 0)
                throw new Exception("No fights to upload.");

            var reportCode = await CreateReportAsync(fileName, description, visibility, serverOrRegion,
                guildId, _parser.ParserVersion, 2, cancellationToken).ConfigureAwait(false);
            try
            {
                for (int i = 0; i < uploads.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int segmentId = i + 1;
                    var u = uploads[i];
                    await WithRetryAsync(() => UploadMasterTableAsync(reportCode, u.MasterTable, segmentId, cancellationToken), cancellationToken).ConfigureAwait(false);
                    await WithRetryAsync(() => UploadSegmentAsync(reportCode, u.Fight, segmentId, u.ReportStartTime, u.FightEndTime, false, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                // A report that was created but never ended stays "in progress" on the
                // player's account, so it is closed on failure and cancellation as well.
                await TerminateReportAsync(reportCode).ConfigureAwait(false);
            }
            UploadLog.Info("Upload complete.");
            return reportCode;
        }

        public async Task<string> UploadLogAsync(string logPath, int serverOrRegion, string regionCode, int visibility, string guildId, string description,
            CancellationToken cancellationToken = default)
        {
            var fileName = Path.GetFileName(logPath);
            ParserEngine.IncrementalUploadResult result = null;
            string reportCode = null;
            try
            {
                result = await _parser.ProcessAndUploadLogAsync(
                    logPath,
                    regionCode,
                    async parserVersion =>
                    {
                        reportCode = await CreateReportAsync(
                            fileName,
                            description,
                            visibility,
                            serverOrRegion,
                            guildId,
                            parserVersion,
                            2,
                            cancellationToken).ConfigureAwait(false);
                        return reportCode;
                    },
                    async (masterTable, fight, segmentId, startTime, endTime) =>
                    {
                        await WithRetryAsync(() => UploadMasterTableAsync(
                            reportCode, masterTable, segmentId, cancellationToken), cancellationToken).ConfigureAwait(false);
                        await WithRetryAsync(() => UploadSegmentAsync(
                            reportCode, fight, segmentId, startTime, endTime, false, cancellationToken), cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!string.IsNullOrEmpty(reportCode))
                    await TerminateReportAsync(reportCode).ConfigureAwait(false);
            }

            if (result == null)
                throw new Exception("Upload did not produce a result.");
            // Not a fault: the newest log simply has no fight yet, and no report was created for it.
            if (result.FightCount == 0)
                throw new FflogsUploadFailure(TigerACT.Protocol.FflogsUploadProtocol.NoFights, "The log contains no fight to upload.");
            LastUploadFightCount = result.FightCount;

            UploadLog.Info("Upload complete.");
            return result.ReportCode;
        }

        public void StartLiveLog(string logDirectory, int serverOrRegion, string regionCode, int visibility, string guildId, string description, bool uploadPreviousFights)
        {
            if (IsLiveLogging) { UploadLog.Warn("Live logging already in progress"); return; }
            var liveLogCts = new CancellationTokenSource();
            _liveLogCts?.Dispose();
            _liveLogCts = liveLogCts;
            _isLiveLogging = true;
            Volatile.Write(ref _liveFightCount, 0);
            _liveReportCode = null;
            _liveError = null;
            var liveParser = new ParserEngine(HttpClient, _baseUrl, _cacheDirectory);

            _liveLogTask = Task.Run(async () =>
            {
                string reportCode = null;
                var lastMaster = 0;
                var lastSegment = 0;
                try
                {
                    await liveParser.StartLiveLogAsync(logDirectory, regionCode, uploadPreviousFights,
                        async (masterData, fight, segmentId, startTime, endTime, token) =>
                        {
                            // Cancellation can leave a partially sent batch in the parser for the final drain.
                            if (segmentId <= lastSegment) return;
                            if (reportCode == null)
                            {
                                await LiveStepAsync(async () =>
                                {
                                    reportCode = await CreateReportAsync("live.log", description, visibility,
                                        serverOrRegion, guildId, liveParser.ParserVersion, 1, token).ConfigureAwait(false);
                                }, segmentId, token).ConfigureAwait(false);
                                _liveReportCode = reportCode;
                                liveParser.SetReportCode(reportCode);
                            }
                            if (segmentId > lastMaster)
                            {
                                await LiveStepAsync(() => UploadMasterTableAsync(reportCode, masterData, segmentId, token),
                                    segmentId, token).ConfigureAwait(false);
                                lastMaster = segmentId;
                            }
                            await LiveStepAsync(() => UploadSegmentAsync(reportCode, fight, segmentId, startTime, endTime, true, token),
                                segmentId, token).ConfigureAwait(false);
                            lastSegment = segmentId;
                            Interlocked.Increment(ref _liveFightCount);
                        }, liveLogCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (liveLogCts.IsCancellationRequested) { _liveError = null; }
                catch (Exception ex)
                {
                    UploadLog.Error("[LiveLog] Error", ex);
                    // Live upload runs unattended; without this the interface would only show
                    // that it stopped.
                    _liveError = ex.GetBaseException().Message;
                }
                finally
                {
                    liveParser.Dispose();
                    if (reportCode != null)
                    {
                        await TerminateReportAsync(reportCode).ConfigureAwait(false);
                        UploadLog.Info("[LiveLog] Ended.");
                    }
                    if (liveLogCts.IsCancellationRequested) _liveError = null;
                    _isLiveLogging = false;
                }
            });
        }

        public void StopLiveLog()
        {
            if (!IsLiveLogging) return;
            _liveLogCts?.Cancel();
        }

        public async Task WaitForLiveLogAsync()
        {
            if (_liveLogTask == null) return;
            _liveLogCts?.Cancel();
            try { await _liveLogTask.WaitAsync(TerminateTimeout + TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { UploadLog.Warn("[LiveLog] Stop timed out."); }
        }

        // Keep the current segment and report alive until this step succeeds or the player stops.
        private async Task LiveStepAsync(Func<Task> send, int segment, CancellationToken token)
        {
            var seconds = 1;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await send().ConfigureAwait(false);
                    _liveError = null;
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is OperationCanceledException or IOException ||
                    error is HttpRequestException http && (http.StatusCode is null or HttpStatusCode.RequestTimeout or
                        HttpStatusCode.TooManyRequests || (int)http.StatusCode >= 500))
                {
                    _liveError = $"第 {segment} 场同步中断，{seconds} 秒后重试。已同步的场次会保留。";
                    UploadLog.Warn($"[LiveLog] Segment {segment} pending ({error.GetType().Name}).");
                    await Task.Delay(RetryDelay(error, seconds), token).ConfigureAwait(false);
                    seconds = Math.Min(30, seconds * 2);
                }
                catch (Exception error)
                {
                    UploadLog.Error($"[LiveLog] Segment {segment} rejected", error);
                    throw new FflogsUploadFailure(TigerACT.Protocol.FflogsUploadProtocol.Failed,
                        $"第 {segment} 场上传失败，请检查账号和报告设置。");
                }
            }
        }

        internal static HttpRequestException UploadError(HttpResponseMessage response)
        {
            var error = new HttpRequestException($"Upload failed (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter is { } retry)
                error.Data["RetryAfter"] = retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero;
            return error;
        }

        internal static TimeSpan RetryDelay(Exception error, double seconds)
            => error.Data["RetryAfter"] is TimeSpan wait && wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(seconds);

        internal static async Task WithRetryAsync(Func<Task> action, CancellationToken cancellationToken, int maxRetries = MaxRetries)
        {
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await action().ConfigureAwait(false); return; }
                catch (Exception ex) when (attempt < maxRetries && !cancellationToken.IsCancellationRequested &&
                    (ex is TaskCanceledException or IOException || ex is HttpRequestException http &&
                        (http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                         (int)http.StatusCode >= 500)))
                {
                    var delay = RetryDelay(ex, Math.Pow(2, attempt));
                    UploadLog.Warn($"[Retry] {attempt + 1}/{maxRetries} failed ({ex.GetType().Name}). Retrying in {delay.TotalSeconds}s");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static string GenerateWebKitBoundary()
        {
            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
            var random = new Random();
            var suffix = new char[16];
            for (int i = 0; i < suffix.Length; i++) suffix[i] = chars[random.Next(chars.Length)];
            return $"----WebKitFormBoundary{new string(suffix)}";
        }

        private static HttpContent CreateStringPart(string name, string value)
        {
            var content = new StringContent(value);
            content.Headers.ContentType = null;
            content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("form-data") { Name = $"\"{name}\"" };
            return content;
        }

        private static HttpContent CreateFilePart(string name, string filename, byte[] data)
        {
            var content = new ByteArrayContent(data);
            content.Headers.Clear();
            content.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"{name}\"; filename=\"{filename}\"");
            content.Headers.TryAddWithoutValidation("Content-Type", "application/zip");
            return content;
        }

        private static byte[] ZipLogTxt(string contents)
        {
            using (var ms = new MemoryStream())
            {
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                {
                    var entry = zip.CreateEntry("log.txt");
                    using (var es = entry.Open())
                    using (var writer = new StreamWriter(es))
                        writer.Write(contents);
                }
                return ms.ToArray();
            }
        }

        private static async Task<bool> IsHtmlAsync(HttpResponseMessage response, CancellationToken token)
        {
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return body.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal);
        }

        private async Task UploadPartAsync(string path, CancellationToken token, params HttpContent[] parts)
        {
            var boundary = GenerateWebKitBoundary();
            using var content = new MultipartFormDataContent(boundary);
            // The server expects an unquoted boundary.
            content.Headers.Remove("Content-Type");
            content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
            foreach (var part in parts) content.Add(part);

            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await HttpClient.SendAsync(request, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw UploadError(response);
            if (await IsHtmlAsync(response, token).ConfigureAwait(false))
                throw new HttpRequestException("Unexpected HTML upload response.");
        }

        private Task UploadMasterTableAsync(string reportCode, string masterTableContent, int segmentId,
            CancellationToken cancellationToken)
            => UploadPartAsync($"/desktop-client/set-report-master-table/{reportCode}", cancellationToken,
                CreateStringPart("segmentId", segmentId.ToString()),
                CreateStringPart("isRealTime", "false"),
                CreateFilePart("logfile", "blob", ZipLogTxt(masterTableContent)));

        private async Task UploadSegmentAsync(string reportCode, FightData fight, int segmentId, long startTime, long endTime, bool isLive,
            CancellationToken cancellationToken)
        {
            var eventsContent = $"{fight.LogVersion}|{fight.GameVersion}\n{fight.EventCount}\n{fight.EventsString}";
            var zipBytes = ZipLogTxt(eventsContent);

            var parameters = JsonSerializer.Serialize(new
            {
                startTime,
                endTime,
                mythic = 0,
                isLiveLog = isLive,
                isRealTime = false,
                inProgressEventCount = 0,
                segmentId,
            });

            await UploadPartAsync($"/desktop-client/add-report-segment/{reportCode}", cancellationToken,
                CreateFilePart("logfile", "blob", zipBytes),
                CreateStringPart("parameters", parameters)).ConfigureAwait(false);
        }

        private async Task TerminateReportAsync(string reportCode)
        {
            try
            {
                using (var timeout = new CancellationTokenSource(TerminateTimeout))
                {
                    await WithRetryAsync(async () =>
                    {
                        using var response = await HttpClient.PostAsync($"/desktop-client/terminate-report/{reportCode}", null, timeout.Token).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                            throw UploadError(response);
                    }, timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                UploadLog.Warn($"[TerminateReport] Failed ({ex.GetType().Name}).");
            }
        }

        public void Dispose()
        {
            try
            {
                _liveLogCts?.Cancel();
                _liveLogTask?.Wait(TimeSpan.FromSeconds(5));
                if (_liveLogTask?.IsCompleted == true) _liveLogCts?.Dispose();
            }
            catch { }
            try { _parser?.Dispose(); } catch { }
            try { HttpClient?.Dispose(); } catch { }
        }
    }
}
