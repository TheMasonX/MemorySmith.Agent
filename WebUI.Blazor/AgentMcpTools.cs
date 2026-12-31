using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using WebUI.Blazor.Dashboard.Logging;
using WebUI.Blazor.Logging;

namespace WebUI.Blazor;

/// <summary>The agent's own MCP server: the dashboard's information, for other agents.</summary>
[McpServerToolType]
public sealed class AgentMcpTools(IServiceProvider services)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "get_status", ReadOnly = true)]
    [Description("Current goal, position, health, inventory, nearby entities and Minecraft connection.")]
    public string GetStatus() => Serialize(AgentViews.Status(services));

    [McpServerTool(Name = "get_capabilities", ReadOnly = true)]
    [Description("Bot name, model, supported goals, tools with their input schemas and example chat messages.")]
    public string GetCapabilities() => Serialize(AgentViews.Capabilities(services));

    [McpServerTool(Name = "get_activity", ReadOnly = true)]
    [Description("Chat, model calls, tool calls, action results and journal events in time order. " +
        "Entries are summaries unless includeData is true; use get_activity_entry for one entry's full detail.")]
    public string GetActivity(
        [Description("chat, chat.in, chat.out, llm, tool, action or journal")] string? kind = null,
        [Description("Text to find in the summary or detail")] string? query = null,
        [Description("Only entries after this id, oldest first")] long? after = null,
        int limit = 50,
        [Description("Include prompts, replies, arguments and results")] bool includeData = false) =>
        Serialize(AgentViews.Activity(
            services.GetRequiredService<ActivityLog>(), kind, query, after, limit, includeData));

    [McpServerTool(Name = "get_activity_entry", ReadOnly = true)]
    [Description("One activity entry with full detail, such as a complete prompt and model reply.")]
    public string GetActivityEntry(long id) =>
        services.GetRequiredService<ActivityLog>().Get(id) is { } entry
            ? Serialize(entry)
            : Serialize(new { error = $"No activity entry {id} is held in memory." });

    [McpServerTool(Name = "get_logs", ReadOnly = true)]
    [Description("Recent application and Minecraft adapter log lines.")]
    public string GetLogs(
        int limit = 100,
        [Description("Information, Warning, Error or Fatal")] string? level = null,
        string? source = null,
        string? query = null) =>
        Serialize(services.GetRequiredService<LiveLogBuffer>().Query(limit, level, source, query));

    [McpServerTool(Name = "stop_agent", Destructive = false, Idempotent = true)]
    [Description("Cancel the bot's current goal and queued actions.")]
    public string StopAgent()
    {
        if (services.GetService<AgentBackgroundService>() is not { } agent)
            return Serialize(new { error = "Agent not enabled." });
        agent.CancelGoal();
        return Serialize(new { status = "stop requested" });
    }

    [McpServerTool(Name = "shutdown_agent", Destructive = true)]
    [Description("Disconnect the bot, close the Minecraft adapter and exit the agent application. " +
        "This MCP server goes away with it, and only someone on the host computer can start it again.")]
    public async Task<string> ShutdownAgent() => Serialize(await AgentShutdown.RunAsync(services));

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
