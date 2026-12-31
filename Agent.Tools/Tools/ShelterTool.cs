namespace Agent.Tools;

using Agent.Core;
using System.Text.Json;

public sealed class ShelterTool(IWorldAdapter world) : ITool
{
    public string Name => "BuildShelter";
    public string Description => "Build and verify a temporary one-person refuge using ten blocks or a checked soil column in survival.";
    public JsonElement InputSchema { get; } = JsonSerializer.SerializeToElement(new { type = "object", properties = new { digRefuge = new { type = "boolean" } } });

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var dig = arguments.ValueKind == JsonValueKind.Object &&
            arguments.TryGetProperty("digRefuge", out var flag) && flag.ValueKind == JsonValueKind.True;
        await world.SendActionAsync(ActionFactory.Create(ActionProtocol.Shelter, ("digRefuge", dig)), cancellationToken);
        return new(true, "Shelter requested. Wait for an enclosure observation.");
    }
}
