using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Encounters;

[Trait("Group", "runtime")]
public sealed class LogReplayTimingTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    private static void Play(LogReplayController replay, int count, int spacingMs, int offset = 0)
    {
        var end = Start.AddMilliseconds((count - 1) * spacingMs);
        var snapshot = new ActEncounterSnapshot(Guid.NewGuid(), Start, end, "Zone", "Boss", []);
        var pull = new ImportedLogEncounter(0, snapshot, ImportedLogOutcome.Unknown, 0, count - 1, count, []);
        var lines = Enumerable.Range(0, count).Select(i => $"00|{Start.AddMilliseconds(i * spacingMs):O}|{i}").ToArray();
        replay.StartFromLines(lines, pull, new LogReplayOptions(UpdateLiveMeter: false), startOffsetLines: offset);
    }

    [Fact]
    public async Task TruncatedLogDoesNotDispatchPartialReplay()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"00|{Start:O}|0");
            var snapshot = new ActEncounterSnapshot(Guid.NewGuid(), Start, Start, "Zone", "Boss", []);
            var pull = new ImportedLogEncounter(0, snapshot, ImportedLogOutcome.Unknown, 0, 1, 2, []);
            var count = 0;
            using var replay = new LogReplayController((_, _, _, _) => count++);
            replay.Start(path, pull, new LogReplayOptions());
            await replay.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(LogReplayState.Error, replay.Status.State);
            Assert.Equal(0, count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SpeedChangeDuringGapTakesEffectOnResume()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var replay = new LogReplayController((_, _, _, _) => first.TrySetResult());
        Play(replay, 2, 5000);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        replay.Pause();
        replay.SetSpeed(0);
        var done = replay.WaitForCompletionAsync();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(done.IsCompleted);
        replay.Resume();
        await done.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(LogReplayState.Completed, replay.Status.State);
        Assert.Equal(0, replay.Status.Speed);
    }

    [Fact]
    public async Task DenseEventsKeepTheirCumulativeDelay()
    {
        var timer = new System.Diagnostics.Stopwatch();
        using var replay = new LogReplayController((_, _, _, _) => timer.Start());
        Play(replay, 301, 1);
        await replay.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(timer.ElapsedMilliseconds >= 240);
    }

    [Fact]
    public async Task SeekSkipsTheGapBeforeTheSelectedLineAndStopCancelsTheNextLine()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        using var replay = new LogReplayController((_, _, _, _) =>
        {
            Interlocked.Increment(ref count);
            first.TrySetResult();
        });
        Play(replay, 3, 5000, 1);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        replay.Stop();
        await replay.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(1, count);
        Assert.Equal(LogReplayState.Stopped, replay.Status.State);
    }

    [Fact]
    public async Task MemorySeekRestoresContextAndExpiresRemovedStatuses()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        using var replay = new LogReplayController((_, line, _, _) =>
        {
            seen.Add(line[..2]);
            first.TrySetResult();
        }, onOverlayDispatchEnded: () => seen.Add("reset"));
        var end = Start.AddSeconds(5);
        var snapshot = new ActEncounterSnapshot(Guid.NewGuid(), Start, end, "Zone", "Boss", []);
        var pull = new ImportedLogEncounter(0, snapshot, ImportedLogOutcome.Wipe, 0, 3, 4,
            [$"03|{Start:O}|A|Tank", $"11|{Start:O}|1|A"]);
        replay.StartFromLines([
            $"26|{Start:O}|AB|Rampart|10|A|Tank|A|Tank",
            $"26|{Start:O}|AC|Addle|10|A|Tank|B|Boss",
            $"30|{Start:O}|AC|Addle|0|A|Tank|B|Boss",
            $"25|{end:O}|A|Tank|B|Boss"], pull, new(UpdateLiveMeter: false));
        await first.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        replay.SeekToFraction(1);
        await replay.WaitForCompletionAsync().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(["reset", "03", "11", "26", "25", "reset"], seen.TakeLast(6));
        Assert.Equal(2, replay.Markers.Count);
    }
}
