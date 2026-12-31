using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Agent.Core;
using Agent.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class AgentShutdownTests
{
    [Test]
    public async Task Shutdown_ClosesAdapter_AndDoesNotReconnectWhenItsStreamEnds()
    {
        var adapter = new ClosableAdapter();
        using var service = new WebUI.Blazor.AgentBackgroundService(
            adapter, new ToolDispatcher(),
            NullLogger<WebUI.Blazor.AgentBackgroundService>.Instance,
            new MockPlanner(),
            reconnectDelays: [TimeSpan.Zero, TimeSpan.Zero]);
        await service.StartAsync(CancellationToken.None);
        await adapter.Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var adapterStopped = await service.PrepareShutdownAsync();
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(adapterStopped, Is.True);
            Assert.That(adapter.Connections, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ShutdownEndpoint_StopsTheHost_ButNotForOtherSites()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agent:Enabled", "false");
            builder.UseSetting("Agent:AllowUnauthenticatedApi", "true");
        });
        using var client = factory.CreateClient();
        var stopping = factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/agent/shutdown");
        foreign.Headers.Add("Origin", "https://example.com");
        using var refused = await client.SendAsync(foreign);
        var stoppedByForeignSite = stopping.IsCancellationRequested;
        using var accepted = await client.PostAsync("/api/agent/shutdown", null);

        Assert.Multiple(() =>
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(stoppedByForeignSite, Is.False);
            Assert.That(accepted.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(stopping.IsCancellationRequested, Is.True);
        });
    }

    /// <summary>An adapter whose event stream ends when it is told to shut down, like the Node process exiting.</summary>
    private sealed class ClosableAdapter : IWorldAdapter
    {
        private readonly Channel<WorldEvent> _events = Channel.CreateUnbounded<WorldEvent>();

        public TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Connections { get; private set; }
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            Connections++;
            IsConnected = true;
            Connected.TrySetResult();
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default)
        {
            _events.Writer.Complete();
            return Task.FromResult(true);
        }

        public Task SendActionAsync(ActionData action, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async IAsyncEnumerable<WorldEvent> ReceiveEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var worldEvent in _events.Reader.ReadAllAsync(cancellationToken))
                yield return worldEvent;
        }
    }
}
