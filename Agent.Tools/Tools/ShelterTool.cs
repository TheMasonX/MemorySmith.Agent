namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

public sealed class ShelterTool(IWorldAdapter world) : ITool
{
    public string Name => "BuildShelter";
    public string Description => "Build and verify a temporary one-person refuge from ten carried blocks in survival.";
    public JsonElement InputSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        await world.SendActionAsync(new ActionData { Tool = ActionProtocol.Shelter }, cancellationToken);
        return new(true, "Shelter requested. Wait for an enclosure observation.");
    }
}
