#nullable enable

using System.Net;
using System.Net.Sockets;
using System.Text;
using NetCoreServer;
using RainbowMage.OverlayPlugin.Handlers.WebSocket;

namespace RainbowMage.OverlayPlugin.WebSocket;

internal class OverlaySession : WsSession
{
    private EventDispatcher Dispatcher { get; }
    private FFXIVRepository Repository { get; }
    private ILogger Logger { get; }
    private ISocketHandler? Handler { get; set; }

    public OverlaySession(WsServer server, TinyIoCContainer container) : base(server)
    {
        Dispatcher = container.Resolve<EventDispatcher>();
        Repository = container.Resolve<FFXIVRepository>();
        Logger = container.Resolve<ILogger>();
    }

    public override void OnWsConnected(HttpRequest request)
    {
        Logger.Log(LogLevel.Debug, $"Overlay WebSocket session with Id {Id} connected!");

        switch (request.Url)
        {
            case "/ws":
                Handler = new SocketHandler(Logger, Dispatcher, this, IsLocalPeer(Socket?.RemoteEndPoint, Socket?.LocalEndPoint));
                break;
            case "/MiniParse":
            case "/BeforeLogLineRead":
                Handler = new LegacySocketHandler(Logger, Dispatcher, Repository, this);
                break;
        }
    }

    public override void OnWsDisconnected()
    {
        Logger.Log(LogLevel.Debug, $"Overlay WebSocket session with Id {Id} disconnected!");
        Handler?.Dispose();
    }

    public override void OnWsReceived(byte[] buffer, long offset, long size)
    {
        var message = Encoding.UTF8.GetString(buffer, (int)offset, (int)size);
#if DEBUG
        Logger.Log(LogLevel.Trace, $"Overlay WebSocket {Id} received message: {message}");
#endif
        Handler?.OnMessage(message);
    }

    protected override void OnError(SocketError error)
    {
        Handler?.OnError(error);
    }

    // On this PC: a loopback peer, or one connecting from the very address it connected to
    // (a browser here opening the PC's own network address). Another machine cannot complete
    // a handshake from either. An unknown peer counts as remote.
    internal static bool IsLocalPeer(EndPoint? remote, EndPoint? local)
    {
        if (remote is not IPEndPoint remoteEndPoint) return false;
        var address = Unmap(remoteEndPoint.Address);
        if (IPAddress.IsLoopback(address)) return true;
        return local is IPEndPoint localEndPoint && address.Equals(Unmap(localEndPoint.Address));
    }

    // A dual-stack listener reports IPv4 peers as ::ffff:a.b.c.d.
    private static IPAddress Unmap(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
    
