namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Navigates the bot to the specified block coordinates.
/// Hides pathfinding internals from the LLM — it only sees MoveTo(x, y, z).
/// Supports context carry: when x/y/z are not supplied as explicit arguments,
/// the tool reads nearestX/nearestY/nearestZ from arguments (merged from
/// ActionData.Context by the dispatch loop when SearchMemoryTool wrote them).
/// Dispatches {\"action\":\"move\",\"x\":…,\"y\":…,\"z\":…} to the world adapter.
/// </summary>
public sealed class MoveToTool(IWorldAdapter worldAdapter) : ITool
{
    public string Name => "MoveTo";
    public string Description => "Navigate the bot to the specified block coordinates.";

    public JsonElement InputSchema => JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "x": { "type": "integer", "description": "Target X coordinate" },
            "y": { "type": "integer", "description": "Target Y coordinate" },
            "z": { "type": "integer", "description": "Target Z coordinate" },
            "meetPlayer": { "type": "string" },
            "recoverDrops": { "type": "boolean" },
            "playerCommand": { "type": "boolean" },
            "followPlayer": { "type": "string", "description": "Keep following this visible player" },
            "nearestX": { "type": "integer", "description": "Context-carried X coordinate (from SearchMemory)" },
            "nearestY": { "type": "integer", "description": "Context-carried Y coordinate (from SearchMemory)" },
            "nearestZ": { "type": "integer", "description": "Context-carried Z coordinate (from SearchMemory)" }
          },
          "required": []
        }
        """).RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        // Priority: explicit x/y/z arguments, then context-carried nearestX/Y/Z
        if (!ToolCoordinates.TryRead(arguments, "x", "y", "z", out var x, out var y, out var z) &&
            !ToolCoordinates.TryRead(arguments, "nearestX", "nearestY", "nearestZ", out x, out y, out z))
            return new ToolResult(false, "MoveTo requires integer x, y, z arguments (or nearestX/Y/Z from context).");

        var action = new ActionData
        {
            Tool = ActionProtocol.Move,
            Arguments = { ["x"] = x, ["y"] = y, ["z"] = z }
        };

        if (arguments.TryGetProperty("followPlayer", out var target) && target.ValueKind == JsonValueKind.String)
            action.Arguments["followPlayer"] = target.GetString();

        if (arguments.TryGetProperty("meetPlayer", out var meet) && meet.ValueKind == JsonValueKind.String)
            action.Arguments["meetPlayer"] = meet.GetString();
        if (arguments.TryGetProperty("recoverDrops", out var recover) && recover.ValueKind == JsonValueKind.True)
            action.Arguments["recoverDrops"] = true;
        if (arguments.TryGetProperty("playerCommand", out var commanded) && commanded.ValueKind == JsonValueKind.True)
            action.Arguments["playerCommand"] = true;
        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"MoveTo({x},{y},{z}) dispatched.");
    }
}
