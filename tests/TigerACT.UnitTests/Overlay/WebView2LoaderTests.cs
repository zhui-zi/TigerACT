using TigerACT.ActRuntime;

namespace TigerACT.UnitTests.Overlay;

[Trait("Group", "runtime")]
public class WebView2LoaderTests
{
    [Fact]
    public void OnlyLastOwnerReleasesSharedPath()
    {
        var first = new WebView2LoaderManager();
        var second = new WebView2LoaderManager();
        var path = Path.Combine(Environment.SystemDirectory, "kernel32.dll");
        var other = Path.Combine(Environment.SystemDirectory, "user32.dll");
        try
        {
            first.Acquire(path);
            first.Acquire(path);
            second.Acquire(path);
            first.Release();
            first.Release();
            Assert.Throws<InvalidOperationException>(() => first.Acquire(other));
            second.Release();
            first.Acquire(other);
        }
        finally
        {
            first.Release();
            second.Release();
        }
    }
}
