namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Tosses an item from the bot's inventory onto the ground so it can be scanned and picked up later.
/// </summary>
public sealed class DropItemTool(IWorldAdapter worldAdapter) : ITool
{
    public const int DefaultCount = 1;

    public string Name => "DropItem";
    public string Description =>
        "Drop items from the bot's inventory onto the ground. Requires 'item'; optional 'count' (default 1).";

    private static readonly JsonDocument _schemaDoc = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "item": { "type": "string", "description": "Item name to drop, e.g. oak_log" },
            "count": { "type": "integer", "description": "Number to drop (default 1)" }
          },
          "required": ["item"]
        }
        """);

    public JsonElement InputSchema => _schemaDoc.RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (!arguments.TryGetProperty("item", out var itemEl) || itemEl.GetString() is not { Length: > 0 } item)
            return new ToolResult(false, "DropItem requires an 'item' argument.");

        var count = ToolLimits.ReadClamped(arguments, "count", DefaultCount, 1, int.MaxValue);
        var action = new ActionData
        {
            Tool = ActionProtocol.DropItem,
            Arguments = { ["item"] = item, ["count"] = count },
        };

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"DropItem({item}, {count}) dispatched.");
    }
}

/// <summary>
/// Walks to a dropped item entity near the bot and waits for it to be collected.
/// Completion is reported by the normal <c>itemCollected</c> event.
/// </summary>
public sealed class PickUpItemTool(IWorldAdapter worldAdapter) : ITool
{
    public const int DefaultRadius = 8;
    public const int MaxRadius = 24;

    public string Name => "PickUpItem";
    public string Description =>
        "Walk to and pick up a dropped item near the bot. Optional 'item' name and 'radius' (default 8, max 24).";

    private static readonly JsonDocument _schemaDoc = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "item": { "type": "string", "description": "Dropped item name to pick up (optional; nearest if omitted)" },
            "radius": { "type": "integer", "description": "Search radius in blocks (default 8, max 24)" }
          }
        }
        """);

    public JsonElement InputSchema => _schemaDoc.RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var radius = ToolLimits.ReadClamped(arguments, "radius", DefaultRadius, 1, MaxRadius);
        var item = arguments.TryGetProperty("item", out var itemEl) ? itemEl.GetString() : null;

        var action = new ActionData
        {
            Tool = ActionProtocol.PickUpItem,
            Arguments = { ["radius"] = (object?)radius },
        };
        if (!string.IsNullOrWhiteSpace(item))
            action.Arguments["item"] = item;

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"PickUpItem(item={item ?? "nearest"}, radius={radius}) dispatched.");
    }
}
