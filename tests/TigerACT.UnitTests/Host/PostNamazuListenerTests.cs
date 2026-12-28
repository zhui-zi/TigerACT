using System.Net;
using System.Net.Sockets;
using TigerACT.Host;

namespace TigerACT.UnitTests.Host;

[Trait("Group", "runtime")]
public sealed class PostNamazuListenerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoopbackBindingRetriesSharingViolationsOnlyWithinItsBudget(bool release)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var prefix = $"http://127.0.0.1:{((IPEndPoint)occupied.LocalEndpoint).Port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        var delays = new List<int>();
        void Start() => HostPluginBridge.StartLoopbackListener(listener, ms =>
        {
            delays.Add(ms);
            if (release) occupied.Stop();
        });
        if (release)
        {
            Start();
            Assert.True(listener.IsListening);
            Assert.Equal(prefix, Assert.Single(listener.Prefixes));
            Assert.Equal(50, Assert.Single(delays));
        }
        else
        {
            Assert.Equal(32, Assert.Throws<HttpListenerException>(Start).ErrorCode);
            Assert.False(listener.IsListening);
            Assert.Equal([50, 100, 200, 400, 800], delays);
        }
    }
}
