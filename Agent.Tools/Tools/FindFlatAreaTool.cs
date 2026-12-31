namespace Agent.Tools;

// ──────────────────────────────────────────────────────────────────────────────
// Sprint 3b — FindFlatAreaTool
//
// Scans a radius around the bot for a flat, buildable area. The Node.js adapter
// samples columns within the radius looking for solid ground topped by at least
// minFlatBlocks of contiguous air. The best candidate is returned as a
// "flatAreaFound" world event.
//
// Sprint 25 P0-A: defaults unified with JS adapter constants
//   (FLAT_AREA_SCAN_RADIUS=32, FLAT_AREA_MIN_SIZE=25).
//   Safe integer parsing via TryGetInt32 to handle scientific notation gracefully.
// ──────────────────────────────────────────────────────────────────────────────

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Find a flat, contiguous area near the bot suitable for building.
/// Dispatches <c>findFlatArea</c> to the Node.js/Mineflayer adapter which
/// scans columns of blocks and picks the best candidate.
/// </summary>
public sealed class FindFlatAreaTool(IWorldAdapter worldAdapter) : ITool
{
    public string Name => "FindFlatArea";
    public string Description =>
        "Scan a radius around the bot for a flat, buildable area. " +
        "Returns the center coordinates of the best candidate (solid ground + air above). " +
        "Use 'radius' (default 32) to control search radius and 'minFlatArea' (default 25) " +
        "for the minimum number of contiguous flat blocks required.";

    // Cache the document so the returned JsonElement is never backed by a disposed object.
    // (Returning JsonDocument.Parse(...).RootElement directly is a correctness bug —
    // the document is disposed immediately, leaving the element over freed memory.)
    private static readonly JsonDocument _schemaDoc = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "radius": {
              "type": "integer",
              "description": "Search radius in blocks from current position (default 32)"
            },
            "minFlatArea": {
              "type": "integer",
              "description": "Minimum number of flat contiguous blocks required (default 25, i.e. 5x5)"
            }
          },
          "required": []
        }
        """);

    public JsonElement InputSchema => _schemaDoc.RootElement;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return new ToolResult(false, "FindFlatArea requires an argument object.");
        var radius = ToolLimits.ReadClamped(arguments, "radius", 32, 1, ToolLimits.MaxScanRadius);
        var diameter = radius * 2 + 1;
        var minFlatArea = ToolLimits.ReadClamped(arguments, "minFlatArea", 25, 1, diameter * diameter);

        var action = new ActionData
        {
            Tool = ActionProtocol.FindFlatArea,
            Arguments =
            {
                ["radius"]     = (object?)radius,
                ["minFlatArea"] = (object?)minFlatArea,
            },
        };

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"FindFlatArea(radius={radius}, minFlatArea={minFlatArea}) dispatched.");
    }
}
