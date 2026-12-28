using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public sealed class OverlayBrowserLifetimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlySuccessfulNavigationOrManualReopenResetsTheRetryLimit(bool navigated)
    {
        var lifetime = new OverlayBrowserLifetime();
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            Assert.Equal(BrowserRecoveryDecision.Recreate, lifetime.RequestRecovery());
            Assert.Equal(BrowserRecoveryDecision.Ignore, lifetime.RequestRecovery());
            Assert.False(lifetime.TryManualRetry());
            lifetime.FinishRecovery();
        }

        Assert.Equal(BrowserRecoveryDecision.LimitReached, lifetime.RequestRecovery());
        if (navigated)
            lifetime.NavigationSucceeded();
        else
            Assert.True(lifetime.TryManualRetry());

        Assert.Equal(BrowserRecoveryDecision.Recreate, lifetime.RequestRecovery());
    }

    [Fact]
    public void ScheduledRecoveryCannotRestartDuringShutdown()
    {
        var lifetime = new OverlayBrowserLifetime();
        Assert.Equal(BrowserRecoveryDecision.Recreate, lifetime.RequestRecovery());
        Assert.True(lifetime.BeginShutdown());
        Assert.False(lifetime.BeginShutdown());
        lifetime.FinishRecovery();
        lifetime.NavigationSucceeded();
        Assert.True(lifetime.IsClosing);
        Assert.False(lifetime.TryManualRetry());
        Assert.Equal(BrowserRecoveryDecision.Ignore, lifetime.RequestRecovery());
    }

    [Fact]
    public async Task ShutdownWaitsForEveryControlAndReleasesTheLoaderOnce()
    {
        var lifetime = new OverlayBrowserLifetime();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        void Release()
        {
            Interlocked.Increment(ref count);
            released.TrySetResult();
        }

        Assert.Same(first.Task, lifetime.TrackInitialization(first.Task));
        Assert.Same(second.Task, lifetime.TrackInitialization(second.Task));
        Assert.True(lifetime.BeginShutdown());
        lifetime.ReleaseWhenIdle(Release);
        second.SetResult();
        Assert.False(lifetime.Initialization.IsCompleted);
        Assert.False(released.Task.IsCompleted);
        first.SetCanceled(TestContext.Current.CancellationToken);
        await released.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        lifetime.ReleaseWhenIdle(Release);
        Assert.True(lifetime.Initialization.IsCanceled);
        Assert.Equal(1, count);
    }
}
