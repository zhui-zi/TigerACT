using System.Text;
using TigerACT.Host.FflogsUpload;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "upload")]
public sealed class LogFileHelperTests
{
    [Fact]
    public async Task ManualAndLiveReadsPreserveByteOffsetsAndHandleDifferentLineEndings()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string header = "253|初始化";
            const string last = "33|结束";
            File.WriteAllText(path, header + "\r\n" + last, Encoding.UTF8);
            var live = await LogFileHelper.ReadBatchSharedAsync(path, 0);
            Assert.Equal(header, Assert.Single(live.Lines));
            Assert.Equal(Encoding.UTF8.GetPreamble().Length + Encoding.UTF8.GetByteCount(header + "\r\n"),
                live.CurrentPosition);
            var manual = await LogFileHelper.ReadBatchSharedAsync(path, live.CurrentPosition, includeFinalLine: true);
            Assert.Equal(last, Assert.Single(manual.Lines));
            Assert.Equal(new FileInfo(path).Length, manual.CurrentPosition);
            Assert.True(manual.EndOfFile);
            File.AppendAllText(path, "|extra\n");
            var resumed = await LogFileHelper.ReadBatchSharedAsync(path, live.CurrentPosition);
            Assert.Equal(last + "|extra", Assert.Single(resumed.Lines));
            var split = await LogFileHelper.ReadBatchSharedAsync(path, 0,
                maximumByteCount: (int)live.CurrentPosition + 4, includeFinalLine: true);
            Assert.False(split.EndOfFile);
            Assert.Equal(live.CurrentPosition, split.CurrentPosition);
            Assert.Equal(header, Assert.Single(split.Lines));
        }
        finally { File.Delete(path); }
    }
}
