namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Mines specified blocks near the bot's current position.
/// Dispatches {\"action\":\"mine\",\"block\":\"minecraft:oak_log\",\"count\":5} to the world adapter.
/// </summary>
public sealed class MineBlockTool(IWorldAdapter worldAdapter) : ITool
{
    public string Name => "MineBlock";
    public string Description => "Mine specified blocks near the bot. Requires block name and optional count.";

    public JsonElement InputSchema => JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "block": { "type": "string", "description": "Block name to mine, e.g. minecraft:oak_log" },
            "salvage": { "type": "boolean", "description": "Allow requested structural salvage" },
            "count": { "type": "integer", "description": "Number of blocks to mine (default: 1)" },
            "forShelter": { "type": "boolean" },
            "x": { "type": "integer", "description": "Exact block X to mine (optional; requires y and z)" },
            "y": { "type": "integer", "description": "Exact block Y to mine (optional; requires x and z)" },
            "z": { "type": "integer", "description": "Exact block Z to mine (optional; requires x and y)" }
          },
          "required": ["block"]
        }
        """).RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (!arguments.TryGetProperty("block", out var blockEl))
            return new ToolResult(false, "MineBlock requires a 'block' argument.");

        string block = blockEl.GetString() ?? "minecraft:oak_log";
        int count = 1;
        if (arguments.TryGetProperty("count", out var countEl))
            count = countEl.GetInt32();

        var action = new ActionData
        {
            Tool = ActionProtocol.Mine,
            Arguments = { ["block"] = block, ["count"] = count }
        };

        if (arguments.TryGetProperty("forShelter", out var shelter) && shelter.ValueKind == JsonValueKind.True)
            action.Arguments["forShelter"] = true;

        if (arguments.TryGetProperty("salvage", out var salvage) && salvage.ValueKind == JsonValueKind.True)
            action.Arguments["salvage"] = true;
        bool hasX = arguments.TryGetProperty("x", out var xEl);
        bool hasY = arguments.TryGetProperty("y", out var yEl);
        bool hasZ = arguments.TryGetProperty("z", out var zEl);
        bool hasExact = hasX && hasY && hasZ;
        if (hasExact)
        {
            action.Arguments["x"] = xEl.GetInt32();
            action.Arguments["y"] = yEl.GetInt32();
            action.Arguments["z"] = zEl.GetInt32();
        }

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, hasExact
            ? $"MineBlock({block}, {count}) at ({action.Arguments["x"]},{action.Arguments["y"]},{action.Arguments["z"]}) dispatched."
            : $"MineBlock({block}, {count}) dispatched.");
    }
}
