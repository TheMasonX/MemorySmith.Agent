using System.Text.Json;
using Agent.Core;
using Agent.Planning;
using Agent.Planning.Llm;
using Agent.Tools;
using Agent.World.Minecraft;
using Microsoft.Extensions.Options;
using WebUI.Blazor.Logging;

namespace WebUI.Blazor;

/// <summary>Read models shared by the REST API and the MCP server so the two cannot drift.</summary>
public static class AgentViews
{
    public static object Status(IServiceProvider services)
    {
        var agent = services.GetService<AgentBackgroundService>();
        var currentAction = agent?.GetCurrentAction();
        var facts = agent?.WorldState.Facts;

        // Sprint 55 Wave C: parse structured entity data for dashboard/API.
        IReadOnlyList<ObservedEntityDto>? entities = null;
        if (facts?.TryGetValue("nearbyEntitiesRaw", out var raw) == true && raw is string rawJson)
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<ObservedEntityDto[]>(rawJson);
                if (parsed is { Length: > 0 })
                    entities = parsed;
            }
            catch (JsonException ex)
            {
                services.GetRequiredService<ILogger<Program>>()
                    .LogWarning(ex, "Failed to parse nearbyEntitiesRaw for agent status.");
            }
        }

        return new
        {
            Status              = agent is null ? "disabled" : agent.CurrentGoal is null ? "idle" : "active",
            Connected           = services.GetService<IWorldAdapter>()?.IsConnected ?? false,
            Goal                = agent?.CurrentGoal?.Name,
            GoalDescription     = agent?.CurrentGoal?.Description,
            GoalPhases          = agent?.CurrentGoal?.Phases,
            Health              = agent?.WorldState.Health ?? 0,
            Food                = agent?.WorldState.Food ?? 0,
            Position            = agent?.WorldState.Position,
            CurrentAction       = currentAction is not null
                ? new { tool = currentAction.Tool, args = currentAction.Arguments }
                : null,
            Inventory           = agent?.WorldState.Inventory,
            NearbyEntities      = entities,
            BlockBelow          = facts?.TryGetValue("blockBelow", out var below) == true ? below as string : null,
            QueuedActions       = agent?.GetPendingActions().Count ?? 0,
            ConsecutiveFailures = agent?.ConsecutiveFailures ?? 0,
            Uncertainty         = services.GetService<IWorldModel>()?.Uncertainty ?? 0.0,
        };
    }

    /// <summary>What a player can ask for and how the bot is set up. Never includes secrets.</summary>
    public static object Capabilities(IServiceProvider services)
    {
        var chat = services.GetService<ChatOptions>();
        var minecraft = services.GetService<IOptions<MinecraftAdapterConfig>>()?.Value;
        var tools = (services.GetService<IToolCaller>() as ToolDispatcher)?.All ?? [];

        return new
        {
            BotName = minecraft?.BotUsername,
            Minecraft = minecraft is null ? null : new { Host = minecraft.ServerHost, Port = minecraft.ServerPort },
            Llm = chat is null ? null : new { Enabled = chat.LlmEnabled, Provider = chat.LlmProvider, Model = chat.LlmModel },
            Goals = services.GetService<IGoalFactory>()?.RegisteredGoals ?? [],
            Tools = tools.DistinctBy(t => t.Name).OrderBy(t => t.Name)
                .Select(t => new { t.Name, t.Description, t.InputSchema }),
            ChatExamples = new[]
            {
                "gather 10 oak logs", "craft a wooden pickaxe", "build a small house",
                "follow me", "come here", "status", "inventory", "help", "stop",
                "remember that camp is near the river",
            },
            ActivityKinds = new[]
            {
                Agent.Core.ActivityKinds.ChatIn, Agent.Core.ActivityKinds.ChatOut, Agent.Core.ActivityKinds.Llm,
                Agent.Core.ActivityKinds.Tool, Agent.Core.ActivityKinds.Action, Agent.Core.ActivityKinds.Journal,
            },
        };
    }

    public static object Activity(
        ActivityLog log, string? kind, string? text, long? after, int limit, bool includeData)
    {
        var entries = log.Query(kind, text, after, limit);
        return new
        {
            LatestId = log.LatestId,
            Entries = includeData ? entries : [.. entries.Select(e => e with { Data = null })],
        };
    }
}
