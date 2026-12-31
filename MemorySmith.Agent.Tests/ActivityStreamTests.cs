using System.Net;
using System.Text;
using System.Text.Json;
using Agent.Core;
using Agent.Planning.Llm;
using Agent.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using WebUI.Blazor.Logging;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class ActivityStreamTests
{
    [Test]
    public void Query_FiltersByKindAndText_AndPagesForwardFromAnId()
    {
        var log = new ActivityLog();
        log.Record(ActivityKinds.ChatIn, "<Leo> hello");
        log.Record(ActivityKinds.Tool, "MineBlock ok", new { block = "oak_log" });
        log.Record(ActivityKinds.ChatOut, "<Bot> hi");
        log.Record(ActivityKinds.ChatOut, "<Bot> bye");

        Assert.Multiple(() =>
        {
            Assert.That(log.Query("chat").Select(e => e.Id), Is.EqualTo(new long[] { 1, 3, 4 }));
            Assert.That(log.Query(text: "OAK_LOG").Single().Kind, Is.EqualTo(ActivityKinds.Tool));
            Assert.That(log.Query(limit: 2).Select(e => e.Id), Is.EqualTo(new long[] { 3, 4 }));
            Assert.That(log.Query(after: 1, limit: 2).Select(e => e.Id), Is.EqualTo(new long[] { 2, 3 }));
        });
    }

    [Test]
    public void History_SurvivesRestart_AndIdsContinue()
    {
        var directory = Directory.CreateTempSubdirectory("msa-activity").FullName;
        try
        {
            new ActivityLog(directory).Record(ActivityKinds.ChatIn, "before", new { message = "before" });
            File.AppendAllText(Directory.GetFiles(directory).Single(), "{ truncated" + Environment.NewLine);

            var restored = new ActivityLog(directory);
            restored.Record(ActivityKinds.ChatIn, "after");

            Assert.That(restored.Query().Select(e => (e.Id, e.Summary)),
                Is.EqualTo(new[] { (1L, "before"), (2L, "after") }));
            Assert.That(restored.Get(1)!.Data!.Value.GetProperty("message").GetString(), Is.EqualTo("before"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ModelCalls_AreRecordedWithFullPromptAndReply()
    {
        var log = new ActivityLog();
        var provider = new RecordingLlmProvider(new FixedProvider("the reply"), log, "planner", "test-model");

        await provider.CompleteAsync("system text", "user text");

        var data = log.Query(ActivityKinds.Llm).Single().Data!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(data.GetProperty("purpose").GetString(), Is.EqualTo("planner"));
            Assert.That(data.GetProperty("systemPrompt").GetString(), Is.EqualTo("system text"));
            Assert.That(data.GetProperty("userMessage").GetString(), Is.EqualTo("user text"));
            Assert.That(data.GetProperty("response").GetString(), Is.EqualTo("the reply"));
        });
    }

    [Test]
    public async Task ToolCalls_AreRecordedWithArgumentsAndOutcome()
    {
        var log = new ActivityLog();
        var dispatcher = new ToolDispatcher(new AgentJournal(), activity: log);

        await dispatcher.CallAsync("NoSuchTool", JsonSerializer.SerializeToElement(new { block = "dirt" }));

        var data = log.Query(ActivityKinds.Tool).Single().Data!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(data.GetProperty("success").GetBoolean(), Is.False);
            Assert.That(data.GetProperty("arguments").GetProperty("block").GetString(), Is.EqualTo("dirt"));
        });
    }

    [Test]
    public async Task McpServer_ListsToolsAndReadsActivity_ButRefusesOtherSites()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agent:Enabled", "false");
            builder.UseSetting("Agent:AllowUnauthenticatedApi", "true");
        });
        using var client = factory.CreateClient();
        var marker = Guid.NewGuid().ToString("N");
        factory.Services.GetRequiredService<IActivityLog>().Record(ActivityKinds.ChatIn, marker);

        var (_, tools) = await PostMcpAsync(client,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        var (_, activity) = await PostMcpAsync(client,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_activity","arguments":{"query":"MARKER"}}}"""
                .Replace("MARKER", marker));
        var (foreignStatus, _) = await PostMcpAsync(client,
            """{"jsonrpc":"2.0","id":3,"method":"tools/list"}""", origin: "https://example.com");
        var rest = await client.GetStringAsync("/api/activity?q=" + marker);

        Assert.Multiple(() =>
        {
            Assert.That(tools, Does.Contain("get_activity_entry").And.Contain("stop_agent"));
            Assert.That(activity, Does.Contain(marker));
            Assert.That(foreignStatus, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(JsonDocument.Parse(rest).RootElement.GetProperty("entries").GetArrayLength(), Is.EqualTo(1));
        });
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostMcpAsync(
        HttpClient client, string json, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (origin is not null) request.Headers.Add("Origin", origin);
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed class FixedProvider(string reply) : ILlmProvider
    {
        public string ProviderName => "fixed";
        public bool IsAvailable => true;
        public Task<string?> CompleteAsync(string systemPrompt, string userMessage, CancellationToken ct = default) =>
            Task.FromResult<string?>(reply);
    }
}
