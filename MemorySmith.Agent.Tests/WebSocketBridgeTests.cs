using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Agent.World.Minecraft;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public sealed class WebSocketBridgeTests
{
    [Test]
    public async Task ReceiveAsync_DeliversTypedEventFromWebSocketServer()
    {
        var port = GetAvailablePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var serverTask = SendSpawnEventAsync(listener);
        using var bridge = new WebSocketBridge($"ws://127.0.0.1:{port}/");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await bridge.ConnectAsync(cancellation.Token);
        await using var events = bridge.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();

        Assert.That(await events.MoveNextAsync(), Is.True);
        var spawn = events.Current as SpawnEvent;
        Assert.That(spawn, Is.Not.Null);
        Assert.That(spawn!.Pos, Is.EqualTo(new Position(10, 64, 20)));

        await bridge.CloseAsync(cancellation.Token);
        await serverTask;
    }

    private static async Task SendSpawnEventAsync(HttpListener listener)
    {
        var context = await listener.GetContextAsync();
        var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
        var payload = Encoding.UTF8.GetBytes("{\"event\":\"spawn\",\"x\":10,\"y\":64,\"z\":20}");
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);

        var buffer = new byte[256];
        try
        {
            await socket.ReceiveAsync(buffer, CancellationToken.None);
        }
        catch (WebSocketException)
        {
            // The client may cancel its receive loop immediately after sending close.
        }
        socket.Abort();
    }

    private static int GetAvailablePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}