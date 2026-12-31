using Agent.Core;
using System.Text.Json;

namespace Agent.Tools;

public sealed class ConsumeTool(IWorldAdapter world) : ITool
{
    public string Name => "Consume";
    public string Description => "Eat safe food from inventory when hungry in survival.";
    public JsonElement InputSchema => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        await world.SendActionAsync(ActionFactory.Create(ActionProtocol.Consume), cancellationToken);
        return new ToolResult(true, "Eat requested.");
    }
}

public sealed class EquipArmorTool(IWorldAdapter world) : ITool
{
    public string Name => "EquipArmor";
    public string Description => "Equip the best available armor without replacing stronger worn armor.";
    public JsonElement InputSchema => JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        await world.SendActionAsync(ActionFactory.Create(ActionProtocol.EquipArmor), cancellationToken);
        return new ToolResult(true, "Armor equip requested.");
    }
}
