namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

/// <summary>
/// Scans a cube of blocks around the bot. Read-only. The result arrives asynchronously as
/// <c>AreaScannedEvent</c>, which the background service renders as ASCII and summarizes in chat.
/// </summary>
public sealed class ScanAreaTool(IWorldAdapter worldAdapter) : ITool
{
    public const int DefaultRadius = 3;
    public const int MaxRadius = 6;

    public string Name => "ScanArea";
    public string Description =>
        "Scan a cube of blocks around the bot and describe what is nearby, with an ASCII grid and legend. " +
        "Use 'radius' (default 3, max 6).";

    private static readonly JsonDocument _schemaDoc = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "radius": { "type": "integer", "description": "Half-width of the cube in blocks (default 3, max 6)" }
          }
        }
        """);

    public JsonElement InputSchema => _schemaDoc.RootElement;

    public async Task<ToolResult> ExecuteAsync(
        JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var radius = ToolLimits.ReadClamped(arguments, "radius", DefaultRadius, 1, MaxRadius);

        var action = new ActionData
        {
            Tool = ActionProtocol.ScanArea,
            Arguments = { ["radius"] = (object?)radius },
        };

        await worldAdapter.SendActionAsync(action, cancellationToken);
        return new ToolResult(true, $"ScanArea(radius={radius}) dispatched.");
    }
}
