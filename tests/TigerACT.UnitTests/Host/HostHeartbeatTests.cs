using System.Runtime.InteropServices;
using TigerACT.Host;
using TigerACT.Protocol;
using ThreadEntry = TigerACT.Host.SystemMemoryInfo.ThreadEntry;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class HostHeartbeatTests
{
    [Fact]
    public void ThreadEntryMatchesWindowsX64Layout()
    {
        Assert.Equal(120, Marshal.SizeOf<ThreadEntry>());
        Assert.Equal(52, Marshal.OffsetOf<ThreadEntry>(nameof(ThreadEntry.CreateTime)).ToInt32());
        Assert.Equal(60, Marshal.OffsetOf<ThreadEntry>(nameof(ThreadEntry.ExitTime)).ToInt32());
        Assert.Equal(88, Marshal.OffsetOf<ThreadEntry>(nameof(ThreadEntry.Win32StartAddress)).ToInt32());
        Assert.Equal(96, Marshal.OffsetOf<ThreadEntry>(nameof(ThreadEntry.CaptureTime)).ToInt32());
        Assert.Equal(104, Marshal.OffsetOf<ThreadEntry>(nameof(ThreadEntry.Flags)).ToInt32());
        Assert.Equal(112, Marshal.OffsetOf<ThreadEntry>(nameof(ThreadEntry.ContextRecord)).ToInt32());
    }

    [Fact]
    public void HeartbeatCountsOnlyLiveWorkers()
    {
        var baseline = SystemMemoryInfo.ReadHostCounters().ThreadCount;
        Assert.True(baseline > 0);
        var completed = new Thread[300];
        for (var i = 0; i < completed.Length; i++)
        {
            var worker = completed[i] = new Thread(static () => { }) { IsBackground = true };
            worker.Start();
            worker.Join();
        }

        Thread.Sleep(50);
        var upperBound = Math.Min(baseline + 63, 255);
        var settled = SystemMemoryInfo.ReadHostCounters().ThreadCount;
        Assert.InRange(settled, 1, upperBound);
        Assert.InRange(Program.BuildHeartbeat(0, 0, () => [], () => []).ThreadCount, 1, upperBound);
        GC.KeepAlive(completed);

        using var ready = new CountdownEvent(20);
        using var release = new ManualResetEventSlim();
        var workers = new List<Thread>(20);
        int peak;
        try
        {
            for (var i = 0; i < 20; i++)
            {
                var worker = new Thread(() =>
                {
                    ready.Signal();
                    release.Wait();
                }) { IsBackground = true };
                worker.Start();
                workers.Add(worker);
            }
            Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
            peak = SystemMemoryInfo.ReadHostCounters().ThreadCount;
            Assert.True(peak >= settled + 15, $"Before: {settled}, live: {peak}");
        }
        finally
        {
            release.Set();
            foreach (var worker in workers) worker.Join();
        }

        Thread.Sleep(50);
        Assert.InRange(SystemMemoryInfo.ReadHostCounters().ThreadCount, 1, peak - 15);
        GC.KeepAlive(workers);
    }

    [Fact]
    public void ExceptionsAndDiagnosticMessagesShareTheSameRepeatLimit()
    {
        var error = new InvalidOperationException(nameof(ExceptionsAndDiagnosticMessagesShareTheSameRepeatLimit));
        for (var count = 1; count <= 17; count++)
        {
            var reported = count % 2 == 0
                ? HostPluginBridge.ReportException("test", "startup", error)
                : HostPluginBridge.ReportDiagnosticMessage("test", "startup", error.GetType().FullName!,
                    error.Message, "", "", "", "", DateTimeOffset.UnixEpoch);
            Assert.Equal(count is 1 or 2 or 3 or 4 or 8 or 16, reported);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OptionalDiagnosticsCanFailWithoutInterruptingProgress(bool failHealth)
    {
        var heartbeat = Program.BuildHeartbeat(42, 2,
            () => failHealth ? throw new OutOfMemoryException() : [],
            () => throw new OutOfMemoryException());
        Assert.Equal(42, heartbeat.LastReceivedSequence);
        Assert.Equal(2, heartbeat.ControlQueueLength);
        Assert.True(heartbeat.WorkingSetBytes > 0);
        Assert.True(heartbeat.PrivateBytes > 0);
        Assert.True(heartbeat.ThreadCount > 0);
        Assert.Empty(heartbeat.Plugins);
        Assert.Empty(heartbeat.Stages);

        var stage = new HostPluginStage("test", "load", "ok", "", DateTimeOffset.UtcNow);
        var recovered = Program.BuildHeartbeat(43, 0, () => [], () => [stage]);
        Assert.Equal(43, recovered.LastReceivedSequence);
        Assert.Equal(stage, Assert.Single(recovered.Stages));
    }
}
