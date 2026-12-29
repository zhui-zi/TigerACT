using System.Diagnostics;
using TigerACT.Plugin;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class HostFrameTimingTests
{
    [Fact]
    public void OnlySlowFramesReportTheLongestStageWithACooldown()
    {
        var ms = Stopwatch.Frequency / 1000;
        long next = 0;
        var frame = new HostFrameTiming(0);
        Assert.Null(frame.Finish(50 * ms, ref next));
        frame.Enter("capture", 8 * ms);
        frame.Enter("send", 61 * ms);
        Assert.Contains("capture 53.0 ms", frame.Finish(62 * ms, ref next));
        Assert.Null(new HostFrameTiming(63 * ms).Finish(150 * ms, ref next));
        frame = new HostFrameTiming(12000 * ms);
        frame.Enter("last stage", 12001 * ms);
        Assert.Contains("last stage", frame.Finish(12060 * ms, ref next));
    }
}
