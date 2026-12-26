using System.Net;
using System.Text.Json;

namespace TigerACT.Fflogs;

public enum FflogsFailureKind
{
    CredentialsRejected,
    AccessDenied,
    RateLimited,
    ServerError,
    Timeout,
    Network,
    InvalidResponse,
}

internal sealed class FflogsRequestException(
    FflogsFailureKind kind,
    string message,
    DateTimeOffset? retryAt = null) : Exception(message)
{
    public FflogsFailureKind Kind { get; } = kind;
    public DateTimeOffset? RetryAt { get; } = retryAt;

    internal static FflogsRequestException FromResponse(
        HttpResponseMessage response, string body, bool tokenEndpoint, DateTimeOffset now)
    {
        var oauth = tokenEndpoint ? SafeErrorCode(body) : null;
        var status = response.StatusCode;
        var badClient = oauth is "invalid_client" or "unauthorized_client";
        var category = status switch
        {
            HttpStatusCode.Unauthorized when tokenEndpoint => FflogsFailureKind.CredentialsRejected,
            HttpStatusCode.BadRequest or HttpStatusCode.Forbidden when badClient => FflogsFailureKind.CredentialsRejected,
            HttpStatusCode.Forbidden => FflogsFailureKind.AccessDenied,
            HttpStatusCode.RequestTimeout => FflogsFailureKind.Timeout,
            HttpStatusCode.TooManyRequests => FflogsFailureKind.RateLimited,
            >= HttpStatusCode.InternalServerError => FflogsFailureKind.ServerError,
            _ => FflogsFailureKind.InvalidResponse,
        };

        var after = response.Headers.RetryAfter;
        var retry = after?.Date;
        if (after?.Delta is { } wait)
            retry = wait >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now.Add(wait);

        var operation = tokenEndpoint ? "token endpoint" : "ranking API";
        var detail = oauth is null ? "" : $" ({oauth})";
        return new(category, $"FFLogs {operation}: HTTP {(int)status}{detail}.", retry > now ? retry : null);
    }

    internal static FflogsRequestException FromException(Exception exception, string stage)
    {
        if (exception is FflogsRequestException known)
            return known;

        var (failure, reason) = exception switch
        {
            OperationCanceledException => (FflogsFailureKind.Timeout, "request timed out"),
            HttpRequestException e => (FflogsFailureKind.Network, $"network failure ({e.HttpRequestError})"),
            _ => (FflogsFailureKind.InvalidResponse, "unusable response or ranking data"),
        };
        return new(failure, $"FFLogs {stage}: {reason}.");
    }

    // Never include raw endpoint errors or transport exceptions in diagnostics.
    private static string? SafeErrorCode(string payload)
    {
        try
        {
            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var value) ||
                value.ValueKind != JsonValueKind.String)
                return null;

            var code = value.GetString();
            return code is "invalid_client" or "unauthorized_client" or "invalid_request"
                or "invalid_grant" or "unsupported_grant_type" or "invalid_scope" ? code : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed class FflogsRequestSuppressedException : Exception { }

internal sealed class FflogsRequestGuard(TimeProvider timeProvider)
{
    private static readonly int[] CooldownSeconds = [30, 60, 120, 240, 300];
    private readonly Lock gate = new();
    private (bool Enabled, string Id, string Secret)? identity;
    private long epoch;
    private int backoffIndex;
    private bool recoveryPending;
    private FflogsEstimateStatus? failure;
    private DateTimeOffset? retryAfter;

    public FflogsEstimateStatus? Failure
    {
        get { lock (gate) return failure; }
    }

    public long Synchronize(FflogsSettings settings)
    {
        lock (gate)
        {
            var next = (settings.Enabled, settings.ClientId, settings.ClientSecret);
            if (identity != next)
            {
                identity = next;
                Reset();
            }
            return epoch;
        }
    }

    public bool CanRequest(long expectedGeneration)
    {
        lock (gate)
        {
            if (epoch != expectedGeneration) return false;
            return failure switch
            {
                null => true,
                { State: FflogsEstimateState.RetryWaiting, RetryAt: { } deadline } =>
                    timeProvider.GetUtcNow() >= deadline,
                _ => false,
            };
        }
    }

    public void Check(long expectedGeneration)
    {
        if (!CanRequest(expectedGeneration)) throw new FflogsRequestSuppressedException();
    }

    public bool RecordFailure(long expectedGeneration, FflogsRequestException exception)
    {
        lock (gate)
        {
            if (expectedGeneration != epoch) return false;
            // Invalidate sibling requests before the transport admits another waiter.
            ++epoch;
            recoveryPending = true;
            retryAfter = exception.RetryAt;
            var pause = exception.Kind is FflogsFailureKind.AccessDenied or FflogsFailureKind.CredentialsRejected;
            var next = timeProvider.GetUtcNow().AddSeconds(CooldownSeconds[backoffIndex]);
            if (backoffIndex < CooldownSeconds.Length - 1) ++backoffIndex;
            var mode = pause ? FflogsEstimateState.RequestsPaused : FflogsEstimateState.RetryWaiting;
            failure = new(mode, exception.Message)
            {
                FailureKind = exception.Kind,
                RetryAt = pause || retryAfter > next ? retryAfter : next,
            };
            return true;
        }
    }

    public void RequestManualRetry()
    {
        lock (gate)
        {
            if (failure?.State != FflogsEstimateState.RequestsPaused || retryAfter > timeProvider.GetUtcNow()) return;
            Reset();
        }
    }

    public bool RecordSuccess(long expectedGeneration)
    {
        lock (gate)
        {
            if (epoch != expectedGeneration) return false;
            var recovered = recoveryPending;
            recoveryPending = false;
            failure = null;
            retryAfter = null;
            backoffIndex = 0;
            return recovered;
        }
    }

    private void Reset()
    {
        ++epoch;
        backoffIndex = 0;
        // Server cooldowns apply across configuration changes.
        failure = retryAfter > timeProvider.GetUtcNow() && failure is not null
            ? failure with { State = FflogsEstimateState.RetryWaiting, RetryAt = retryAfter }
            : null;
    }
}
