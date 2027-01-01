namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Scans a cube of blocks around the bot. Read-only. The result arrives asynchronously as
/// <c>AreaScannedEvent</c>, which the background service renders as ASCII and summarizes in chat.
/// </summary>
public sealed class ScanAreaTool(IWorldAdapter worldAdapter) : ITool
{
    public const int DefaultHorizontalRadius = 3;
    public const int DefaultVerticalRadius = 3;
    public const int MaxHorizontalRadius = 12;
    public const int MaxVerticalRadius = 6;
    public const int MaxOffset = 12;

    public string Name => "ScanArea";
    public string Description =>
        "Scan a box of blocks and dropped items around the bot and describe what is nearby. " +
        "Optional: 'rx' and 'rz' (horizontal half-widths, default 3, max 12), 'ry' (vertical half-height, default 3, max 6), " +
        "'ahead' (shift the center N blocks in front of the bot, max 12), 'up' (shift the center N blocks vertically, max 12).";

    private static readonly JsonDocument _schemaDoc = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "rx": { "type": "integer", "description": "East-west half-width in blocks (default 3, max 12)" },
            "ry": { "type": "integer", "description": "Vertical half-height in blocks (default 3, max 6)" },
            "rz": { "type": "integer", "description": "North-south half-width in blocks (default 3, max 12)" },
            "ahead": { "type": "integer", "description": "Shift the scan center this many blocks in front of the bot (max 12)" },
            "up": { "type": "integer", "description": "Shift the scan center this many blocks vertically (max 12, may be negative)" }
          }
        }
        """);

    public JsonElement InputSchema => _schemaDoc.RootElement;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var rx = ToolLimits.ReadClamped(arguments, "rx", DefaultHorizontalRadius, 1, MaxHorizontalRadius);
        var rz = ToolLimits.ReadClamped(arguments, "rz", DefaultHorizontalRadius, 1, MaxHorizontalRadius);
        var ry = ToolLimits.ReadClamped(arguments, "ry", DefaultVerticalRadius, 1, MaxVerticalRadius);
        var ahead = ToolLimits.ReadClamped(arguments, "ahead", 0, -MaxOffset, MaxOffset);
        var up = ToolLimits.ReadClamped(arguments, "up", 0, -MaxOffset, MaxOffset);

        var action = new ActionData
        {
            Tool = ActionProtocol.ScanArea,
            Arguments =
            {
                ["rx"] = (object?)rx,
                ["ry"] = (object?)ry,
                ["rz"] = (object?)rz,
                ["ahead"] = (object?)ahead,
                ["up"] = (object?)up,
            },
        };

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"ScanArea(rx={rx}, ry={ry}, rz={rz}, ahead={ahead}, up={up}) dispatched.");
    }
}
