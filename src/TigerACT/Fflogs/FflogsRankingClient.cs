using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TigerACT.Fflogs;

internal sealed class FflogsRankingClient(
    HttpClient http,
    TimeProvider clock,
    Func<FflogsSettings> settings,
    FflogsRequestGuard guard,
    Action<long, FflogsRequestException> reportFailure) : IDisposable
{
    private const string OAuthUrl = "https://www.fflogs.com/oauth/token";
    private const string ApiUrl = "https://www.fflogs.com/api/v2/client";

    private const string CatalogQuery = """
        query EncounterCatalog($zoneId: Int!) {
          worldData {
            zone(id: $zoneId) { id name frozen encounters { id name } }
            zones { id name frozen partitions { id } difficulties { id } encounters { id name } }
          }
        }
        """;

    private const string RankingsQuery = """
        query RankingPage($encounterId: Int!, $difficulty: Int!, $specName: String!, $page: Int!,
                          $serverRegion: String, $partition: Int, $metric: CharacterRankingMetricType!) {
          worldData {
            encounter(id: $encounterId) {
              name
              characterRankings(metric: $metric, difficulty: $difficulty, specName: $specName,
                                serverRegion: $serverRegion, partition: $partition, page: $page)
            }
          }
        }
        """;

    private readonly SemaphoreSlim requests = new(1, 1);
    private readonly Lock sessionLock = new();
    private volatile Session? session;

    private sealed class Session(FflogsSettings configuration, string bearer, DateTimeOffset expiry)
    {
        public string Bearer { get; } = bearer;

        public bool ValidFor(FflogsSettings current, DateTimeOffset now)
            => expiry > now.AddMinutes(1) && configuration.ClientId == current.ClientId &&
               configuration.ClientSecret == current.ClientSecret;
    }

    internal void ForgetToken()
    {
        lock (sessionLock) session = null;
    }

    internal bool IsAuthenticated(FflogsSettings current)
        => current.Enabled && session?.ValidFor(current, clock.GetUtcNow()) == true;

    internal async Task<IReadOnlyList<FflogsEncounterCatalogEntry>> CatalogAsync(long epoch, CancellationToken token)
    {
        var variables = new { zoneId = CurrentFflogsEncounterTable.ZoneId };
        using var result = await SendQueryAsync(CatalogQuery, variables, epoch, token).ConfigureAwait(false);
        var world = World(result);
        var catalog = new List<FflogsEncounterCatalogEntry>();
        var zones = world.TryGetProperty("zones", out var all) && all.ValueKind == JsonValueKind.Array
            ? all.EnumerateArray().ToArray() : new[] { world.GetProperty("zone") };
        foreach (var zone in zones)
        {
            if (zone.ValueKind != JsonValueKind.Object || Flag(zone, "frozen") ||
                !zone.TryGetProperty("encounters", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            var tier = zone.GetProperty("name").GetString() ?? "";
            static int[] Ids(JsonElement parent, string field) =>
                parent.TryGetProperty(field, out var values) && values.ValueKind == JsonValueKind.Array
                    ? values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object)
                        .Select(v => v.GetProperty("id").GetInt32()).ToArray() : [];
            var partitions = Ids(zone, "partitions");
            var difficulties = Ids(zone, "difficulties");
            foreach (var item in items.EnumerateArray())
            {
                var id = item.GetProperty("id").GetInt32();
                if (id <= 0) continue;
                catalog.Add(new(id, item.GetProperty("name").GetString() ?? "", tier, false,
                    partitions.Length > 0 ? partitions.Max() : null, difficulties.Length == 1 ? difficulties[0] : 0));
            }
        }
        if (catalog.Count == 0) throw new InvalidDataException("No supported FF Logs encounters.");
        return catalog;
    }

    internal sealed class UnrankedJobException : Exception;

    internal static bool IsJobError(string? message)
        => message?.Contains("unmapped class", StringComparison.OrdinalIgnoreCase) == true ||
           message?.Contains("no rankings for this job", StringComparison.OrdinalIgnoreCase) == true ||
           message?.Contains("unknown spec", StringComparison.OrdinalIgnoreCase) == true;
    internal async Task<FflogsRankingPage> PageAsync(RankingTarget target, int page, long epoch, CancellationToken token)
    {
        var variables = new
        {
            encounterId = target.EncounterId,
            difficulty = target.Difficulty,
            specName = target.SpecName,
            page,
            serverRegion = target.Scope.ServerRegion,
            partition = target.Scope.Partition,
            metric = target.Scope.Metric,
        };
        using var result = await SendQueryAsync(RankingsQuery, variables, epoch, token).ConfigureAwait(false);
        var fight = World(result).GetProperty("encounter");
        var name = fight.GetProperty("name").GetString() ?? target.EncounterId.ToString();
        var pageData = fight.GetProperty("characterRankings");
        var samples = pageData.GetProperty("rankings");
        var dps = new double[samples.GetArrayLength()];
        var index = 0;
        foreach (var row in samples.EnumerateArray())
            dps[index++] = row.GetProperty("amount").GetDouble();
        return new(name, Flag(pageData, "hasMorePages"), dps);
    }

    private static JsonElement World(JsonDocument response)
        => response.RootElement.GetProperty("data").GetProperty("worldData");

    private static bool Flag(JsonElement data, string key)
        => data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private FflogsSettings Validate(long epoch)
    {
        var current = settings();
        guard.Synchronize(current);
        guard.Check(epoch);
        if (!current.Enabled || string.IsNullOrWhiteSpace(current.ClientId) || string.IsNullOrWhiteSpace(current.ClientSecret))
            throw new FflogsRequestSuppressedException();
        return current;
    }

    private async Task<JsonDocument> SendQueryAsync(string query, object variables, long epoch, CancellationToken token)
    {
        await requests.WaitAsync(token).ConfigureAwait(false);
        var operation = "token endpoint";
        try
        {
            token.ThrowIfCancellationRequested();
            var key = await AuthenticateAsync(Validate(epoch), epoch, token).ConfigureAwait(false);
            Validate(epoch);
            operation = "ranking API";

            using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json");
            var document = await SendAsync(request, false, token).ConfigureAwait(false);
            try
            {
                if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null &&
                    (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() > 0))
                {
                    if (query == RankingsQuery && errors.ValueKind == JsonValueKind.Array &&
                        errors.EnumerateArray().All(e => e.TryGetProperty("message", out var message) &&
                            IsJobError(message.GetString())))
                        throw new UnrankedJobException();
                        throw new FflogsRequestException(FflogsFailureKind.InvalidResponse,
                            "FFLogs ranking API: HTTP 200 with GraphQL errors.");
                }

                guard.Check(epoch);
                await Task.Delay(150, token).ConfigureAwait(false);
                return document;
            }
            catch
            {
                document.Dispose();
                throw;
            }
        }
        catch (UnrankedJobException) { throw; }
        catch (Exception e) when (e is not FflogsRequestSuppressedException &&
                                  !(e is OperationCanceledException && token.IsCancellationRequested))
        {
            // Publish the failure before another job can reuse the token or issue a request.
            reportFailure(epoch, FflogsRequestException.FromException(e, operation));
            throw new FflogsRequestSuppressedException();
        }
        finally
        {
            requests.Release();
        }
    }

    private async Task<string> AuthenticateAsync(FflogsSettings current, long epoch, CancellationToken token)
    {
        if (session is { } cached && cached.ValidFor(current, clock.GetUtcNow())) return cached.Bearer;

        using var request = new HttpRequestMessage(HttpMethod.Post, OAuthUrl);
        var pair = Encoding.UTF8.GetBytes(string.Concat(current.ClientId, ":", current.ClientSecret));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(pair));
        request.Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]);

        using var response = await SendAsync(request, true, token).ConfigureAwait(false);
        var data = response.RootElement;
        var access = data.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(access))
            throw new FflogsRequestException(FflogsFailureKind.InvalidResponse, "FFLogs token endpoint: missing access token.");

        var seconds = data.TryGetProperty("expires_in", out var expiry) ? expiry.GetInt32() : 3600;
        lock (sessionLock)
        {
            Validate(epoch);
            session = new Session(current, access, clock.GetUtcNow().AddSeconds(Math.Clamp(seconds, 0, 86400)));
        }
        return access;
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, bool oauth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var reply = await http.SendAsync(request, token).ConfigureAwait(false);
        var text = await reply.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (reply.IsSuccessStatusCode) return JsonDocument.Parse(text);

        if (!oauth && reply.StatusCode == HttpStatusCode.Unauthorized) ForgetToken();
        throw FflogsRequestException.FromResponse(reply, text, oauth, clock.GetUtcNow());
    }

    public void Dispose()
    {
        ForgetToken();
        http.Dispose();
        requests.Dispose();
    }
}
