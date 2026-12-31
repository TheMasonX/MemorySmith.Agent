using System.Text.Json;
using Agent.Tools;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public sealed class ToolCoordinateValidationTests
{
    [TestCase("null")]
    [TestCase("{\"x\":1.5,\"y\":4,\"z\":2}")]
    [TestCase("{\"x\":2147483648,\"y\":4,\"z\":2}")]
    [TestCase("{\"x\":\"1\",\"y\":4,\"z\":2}")]
    public async Task InvalidCoordinatesReturnFailure(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var adapter = new MockWorldAdapter();
        var move = await new MoveToTool(adapter).ExecuteAsync(doc.RootElement);
        var place = await new PlaceBlockTool(adapter).ExecuteAsync(doc.RootElement);
        Assert.That(move.Success, Is.False);
        Assert.That(place.Success, Is.False);
    }

    [Test]
    public async Task ScanAndWanderParametersAreBounded()
    {
        using var doc = JsonDocument.Parse("""{"radius":99999,"minFlatArea":-1,"maxDistanceFromSpawn":99999}""");
        var adapter = new MockWorldAdapter();
        await new QueryEntitiesTool(adapter).ExecuteAsync(doc.RootElement);
        await new FindFlatAreaTool(adapter).ExecuteAsync(doc.RootElement);
        await new WanderTool(adapter).ExecuteAsync(doc.RootElement);
        Assert.That(adapter.SentActions[0].Arguments["radius"], Is.EqualTo(64));
        Assert.That(adapter.SentActions[1].Arguments["minFlatArea"], Is.EqualTo(1));
        Assert.That(adapter.SentActions[2].Arguments["maxDistanceFromSpawn"], Is.EqualTo(1024));
    }

    [Test]
    public async Task SurvivalEquipmentToolsDispatchTheirActions()
    {
        using var doc = JsonDocument.Parse("{}");
        var adapter = new MockWorldAdapter();
        await new ConsumeTool(adapter).ExecuteAsync(doc.RootElement);
        await new EquipArmorTool(adapter).ExecuteAsync(doc.RootElement);
        Assert.That(adapter.SentActions.Select(a => a.Tool), Is.EqualTo(new[] { "consume", "equipArmor" }));
    }
}
