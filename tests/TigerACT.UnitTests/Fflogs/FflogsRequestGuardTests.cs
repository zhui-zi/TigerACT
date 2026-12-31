using System.Net;
using System.Text.Json;
using TigerACT.Fflogs;
using TigerACT.Protocol;

namespace TigerACT.UnitTests.Fflogs;

[Trait("Group", "stats")]
public sealed class FflogsRequestGuardTests
{
    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    public void UnknownVisibilityDefaultsToPrivate(int input, int expected)
    {
        var configuration = new FflogsSettings { UploadVisibility = input };
        Assert.Equal(expected, configuration.UploadVisibility);
        var options = configuration.CreateUploadOptions(false);
        Assert.Equal(expected, options.Visibility);
        Assert.Equal(expected, (options with { Visibility = input }).Visibility);
        var fromPipe = JsonSerializer.Deserialize<FflogsUploadOptions>($"{{\"Visibility\":{input}}}");
        Assert.Equal(expected, fromPipe!.Visibility);
    }

    [Fact]
    public void MissingVisibilityCannotPublishByDefault()
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<FflogsUploadOptions>("{}"));

    private readonly Clock clock = new();
    private readonly FflogsSettings settings = new() { Enabled = true, ClientId = "fixture", ClientSecret = "test" };

    [Fact]
    public void RetryAfterSurvivesCredentialChangesAndRejectsLateResults()
    {
        var guard = new FflogsRequestGuard(clock);
        var first = guard.Synchronize(settings);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new(TimeSpan.FromMinutes(2));
        var error = FflogsRequestException.FromResponse(response, "", false, clock.Now);
        Assert.True(guard.RecordFailure(first, error));
        Assert.False(guard.RecordFailure(first, error));
        Assert.False(guard.RecordSuccess(first));

        var next = guard.Synchronize(new FflogsSettings { Enabled = true, ClientId = "other", ClientSecret = "test" });
        guard.RequestManualRetry();
        Assert.Equal(FflogsFailureKind.RateLimited, guard.Failure?.FailureKind);
        Assert.Equal(clock.Now.AddMinutes(2), guard.Failure?.RetryAt);
        clock.Now = clock.Now.AddSeconds(119);
        Assert.False(guard.CanRequest(next));
        clock.Now = clock.Now.AddSeconds(1);
        Assert.True(guard.CanRequest(next));
        Assert.False(guard.CanRequest(first));
        Assert.True(guard.RecordSuccess(next));
        Assert.Null(guard.Failure);
    }

    [Fact]
    public void NetworkFailuresBackOffUntilSuccess()
    {
        var guard = new FflogsRequestGuard(clock);
        var error = new FflogsRequestException(FflogsFailureKind.Network, "offline");
        foreach (var seconds in new[] { 30, 60, 120, 240, 300, 300 })
        {
            var attempt = guard.Synchronize(settings);
            Assert.True(guard.CanRequest(attempt));
            Assert.True(guard.RecordFailure(attempt, error));
            clock.Now = clock.Now.AddSeconds(seconds);
            Assert.Equal(clock.Now, guard.Failure?.RetryAt);
        }
        Assert.True(guard.RecordSuccess(guard.Synchronize(settings)));
        Assert.True(guard.RecordFailure(guard.Synchronize(settings), error));
        Assert.Equal(clock.Now.AddSeconds(30), guard.Failure?.RetryAt);
    }

    [Fact]
    public void ManualRetryClearsLocalNetworkDelay()
    {
        var guard = new FflogsRequestGuard(clock);
        var attempt = guard.Synchronize(settings);
        Assert.True(guard.RecordFailure(attempt, new(FflogsFailureKind.Network, "offline")));
        Assert.False(guard.CanRequest(attempt));
        guard.RequestManualRetry();
        Assert.Null(guard.Failure);
        Assert.True(guard.CanRequest(guard.Synchronize(settings)));
    }
    [Fact]
    public void RejectedCredentialsPauseRequestsWithoutExposingResponseText()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
        const string body = """{"error":"invalid_client","error_description":"private data"}""";
        var error = FflogsRequestException.FromResponse(response, body, true, clock.Now);
        var guard = new FflogsRequestGuard(clock);
        guard.RecordFailure(guard.Synchronize(settings), error);
        Assert.Equal(FflogsEstimateState.RequestsPaused, guard.Failure!.State);
        Assert.Equal(FflogsFailureKind.CredentialsRejected, guard.Failure.FailureKind);
        Assert.DoesNotContain("private data", guard.Failure.Message);
        clock.Now = clock.Now.AddDays(1);
        Assert.False(guard.CanRequest(guard.Synchronize(settings)));
        guard.RequestManualRetry();
        Assert.True(guard.CanRequest(guard.Synchronize(settings)));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
