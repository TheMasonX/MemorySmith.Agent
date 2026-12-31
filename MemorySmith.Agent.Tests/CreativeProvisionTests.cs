using Agent.Core;
using Agent.Planning;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class CreativeProvisionTests
{
    private readonly WorldState creative = new() { GameMode = "creative" };

    [Test]
    public void AbsentCreativeStackDoesNotAbandonPendingPlacement()
    {
        var goal = new global::Agent.Planning.Goals.PlaceBlockGoal("emerald_block");
        Assert.That(goal.HasFailed(creative), Is.False);
        Assert.That(goal.IsComplete(creative), Is.False);
        goal.IncrementDispatched();
        Assert.That(goal.IsComplete(creative), Is.True);
    }

    [TestCase("iron_ore", "iron_ingot")]
    [TestCase("gold_ore", "gold_ingot")]
    [TestCase("ancient_debris", "netherite_scrap")]
    public void SmeltingGrantsCompletionItemToSelf(string input, string output)
    {
        var plan = new HtnTaskLibrary().DecomposeSmeltItem(input, 2, creative);
        Assert.That(plan.Single().Arguments["message"], Is.EqualTo($"/give @s {output} 2"));
    }

    [Test]
    public void CraftingTargetsSelf()
    {
        var plan = new HtnTaskLibrary().DecomposeCraftItem("stick", 4, creative);
        Assert.That(plan.Single().Arguments["message"], Is.EqualTo("/give @s stick 4"));
    }
}
