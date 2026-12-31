using Agent.Core;
using Agent.Planning;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class CreativeProvisionTests
{
    private readonly WorldState creative = new() { GameMode = "creative" };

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
