using Agent.Core;
using Agent.Planning;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class ChatConstructionTests
{
    [TestCase("Leo, build an arch at 112 4 129", "arch")]
    [TestCase("Please build the bridge blueprint at (112, 4, 129).", "bridge")]
    [TestCase("Leo make a small house at 112,4,129", "small-house")]
    public void NamedPrefabWinsOverInventedSteps(string message, string expected)
    {
        var draft = new IntentDraft("yes", "place", "oak_planks", null, 7, null, null, null, 1, null, "", ["place oak_planks"]);
        var result = ChatConstruction.PreferNamedPrefab(draft, message, "Leo");
        Assert.That(result.Blueprint, Is.EqualTo(expected));
        Assert.That(result.NextSteps, Is.Null);
        Assert.That((result.X, result.Y, result.Z), Is.EqualTo((112, 4, 129)));
    }

    [Test]
    public void MultiCellPlanPreservesCoordinatesAndGroupsMaterials()
    {
        var goal = ChatConstruction.CreateLayout(new("dirt", 3, -1, 4, 3),
            ["place dirt at -2 4 3", "place oak_planks at -1 5 3"]);
        Assert.That(goal!.Origin!.X, Is.EqualTo(-2));
        Assert.That(goal.Blocks.Count, Is.EqualTo(3));
        Assert.That(goal.Blueprint.Materials.Single(m => m.Block == "dirt").Quantity, Is.EqualTo(2));
    }

    [TestCase("place dirt at 1 4 3")]
    [TestCase("place dirt")]
    [TestCase("place dirt at 99999999999 4 3")]
    public void RejectsAmbiguousCells(string step) =>
        Assert.That(ChatConstruction.CreateLayout(new("dirt", 2, 1, 4, 3), [step]), Is.Null);
}
