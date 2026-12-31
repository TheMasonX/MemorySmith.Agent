using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Agent.World.Minecraft;
using Microsoft.Extensions.Logging;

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
        Assert.That(spawn!.Health, Is.EqualTo(2), "Fractional damage must not reset HP to 20.");
        Assert.That(spawn!.Pos, Is.EqualTo(new Position(10, 64, 20)));

        await bridge.CloseAsync(cancellation.Token);
        await serverTask;
    }

    [Test]
    public async Task ReceiveAsync_ParsesMineSkips_AndWarnsOnlyForUnrecognisedEvents()
    {
        var port = GetAvailablePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var serverTask = SendEventsAsync(listener,
            "{\"event\":\"somethingNew\"}",
            "{\"event\":\"blockMineSkipped\",\"block\":\"oak_log\",\"x\":1,\"y\":65,\"z\":-2,\"reason\":\"protected\"}");
        var logger = new TestLogger<WebSocketBridge>();
        using var bridge = new WebSocketBridge($"ws://127.0.0.1:{port}/", logger);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await bridge.ConnectAsync(cancellation.Token);
        await using var events = bridge.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();

        Assert.That(await events.MoveNextAsync(), Is.True);
        var skipped = events.Current as BlockMineSkippedEvent;
        Assert.That(skipped, Is.Not.Null);
        Assert.That((skipped!.Block, skipped.Pos, skipped.Reason),
            Is.EqualTo(("oak_log", new Position(1, 65, -2), "protected")));

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0].Message, Does.Contain("somethingNew"));

        await bridge.CloseAsync(cancellation.Token);
        await serverTask;
    }

    [Test]
    public async Task ReceiveAsync_RetryBudgetResetsAfterEachSuccessfulReconnect()
    {
        const int drops = 5; // more than the per-outage retry budget
        var port = GetAvailablePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        using var bridge = new WebSocketBridge($"ws://127.0.0.1:{port}/", retryDelay: TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var accept = AcceptAsync(listener);
        await bridge.ConnectAsync(cancellation.Token);
        await using var events = bridge.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();

        for (var i = 0; i <= drops; i++)
        {
            var socket = await accept;
            await socket.SendAsync(Encoding.UTF8.GetBytes("{\"event\":\"spawn\",\"x\":1,\"y\":2,\"z\":3}"),
                WebSocketMessageType.Text, true, cancellation.Token);
            Assert.That(await events.MoveNextAsync(), Is.True, $"no event after {i} drops");
            if (i == drops) break;
            accept = AcceptAsync(listener);
            socket.Abort();
        }

        await cancellation.CancelAsync();
    }

    [Test]
    public async Task ReceiveAsync_CompletesAndLogsError_WhenReconnectIsExhausted()
    {
        var port = GetAvailablePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var logger = new TestLogger<WebSocketBridge>();
        using var bridge = new WebSocketBridge($"ws://127.0.0.1:{port}/", logger, TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var accept = AcceptAsync(listener);
        await bridge.ConnectAsync(cancellation.Token);
        await using var events = bridge.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();
        var socket = await accept;

        var rejectReconnects = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = 400;
                context.Response.Close();
            }
        });
        socket.Abort();

        Assert.That(await events.MoveNextAsync(), Is.False);
        Assert.That(cancellation.IsCancellationRequested, Is.False);
        await rejectReconnects;
        Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Error), Is.EqualTo(1));
    }

    private static async Task<WebSocket> AcceptAsync(HttpListener listener)
    {
        var context = await listener.GetContextAsync();
        return (await context.AcceptWebSocketAsync(null)).WebSocket;
    }

    private static Task SendSpawnEventAsync(HttpListener listener) =>
        SendEventsAsync(listener, "{\"event\":\"spawn\",\"hp\":1.67,\"x\":10,\"y\":64,\"z\":20}");

    private static async Task SendEventsAsync(HttpListener listener, params string[] messages)
    {
        var context = await listener.GetContextAsync();
        var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
        foreach (var message in messages)
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(message),
                WebSocketMessageType.Text, true, CancellationToken.None);
        }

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