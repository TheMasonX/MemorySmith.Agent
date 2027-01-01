namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Scans for the nearest blocks of a given type and reports whether each is harvestable.
/// Read-only. The result arrives asynchronously as <c>BlocksScannedEvent</c>, which the
/// background service uses to mine an explicit block when the deterministic search fails.
/// </summary>
public sealed class ScanBlocksTool(IWorldAdapter worldAdapter) : ITool
{
    public string Name => "ScanBlocks";
    public string Description =>
        "Scan near the bot for a block type and list the nearest matches with their positions. " +
        "Each result says whether it is harvestable or why not (in a built structure, or a hazard above). " +
        "Use 'block' (e.g. minecraft:oak_log) and 'radius' (default 32, max 64).";

    private static readonly JsonDocument _schemaDoc = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "block": { "type": "string", "description": "Block name to scan for, e.g. minecraft:oak_log" },
            "radius": { "type": "integer", "description": "Search radius in blocks (default 32, max 64)" }
          },
          "required": ["block"]
        }
        """);

    public JsonElement InputSchema => _schemaDoc.RootElement;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("block", out var blockEl) ||
            blockEl.ValueKind != JsonValueKind.String)
            return new ToolResult(false, "ScanBlocks requires a 'block' argument.");

        string block = blockEl.GetString()!;
        var radius = ToolLimits.ReadClamped(arguments, "radius", 32, 1, ToolLimits.MaxScanRadius);

        var action = new ActionData
        {
            Tool = ActionProtocol.ScanBlocks,
            Arguments =
            {
                ["block"] = block,
                ["radius"] = (object?)radius,
            },
        };

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"ScanBlocks({block}, radius={radius}) dispatched.");
    }
}
