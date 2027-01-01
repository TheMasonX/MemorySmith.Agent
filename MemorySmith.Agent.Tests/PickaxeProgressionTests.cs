using Agent.Core;
using Agent.Planning;
using Agent.Planning.Goals;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class PickaxeProgressionTests
{
    [TestCase("birch")]
    [TestCase("spruce")]
    public void StoneFromEmptyInventory(string wood)
    {
        var inventory = new Dictionary<string,int>();
        var planner = new CraftItemGoalDecomposer(new HtnTaskLibrary());
        bool table = false;
        int logs = 0;
        void Use(string item, int n)
        {
            Assert.That(inventory.GetValueOrDefault(item),Is.GreaterThanOrEqualTo(n),item);
            inventory[item] -= n;
        }
        void Add(string item,int n) => inventory[item] = inventory.GetValueOrDefault(item)+n;
        for (int step=0; step<18 && !inventory.ContainsKey("stone_pickaxe"); step++)
        {
            var state = new WorldState().With(b=>b.SetGameMode("survival").SetInventory(inventory)
                .SetFact("nearTable",table.ToString(),FactSource.Observed));
            var action = planner.Decompose(new CraftItemGoal("stone_pickaxe"),state).Actions.Single();
            var n = Convert.ToInt32(action.Arguments["count"]);
            if (action.Tool=="MineBlock")
            {
                if (action.Arguments["block"]?.ToString()=="#logs") { logs+=n; Add(wood+"_log",n); }
                else
                {
                    Assert.That(action.Arguments["block"],Is.EqualTo("stone"));
                    Assert.That(inventory.GetValueOrDefault("wooden_pickaxe"),Is.EqualTo(1));
                    Add("cobblestone",n);
                }
                continue;
            }
            string id = action.Arguments["item"]!.ToString()!;
            if (id==wood+"_planks") Use(wood+"_log",n/4);
            else if (id=="crafting_table") Use(wood+"_planks",4);
            else if (id=="stick") Use(wood+"_planks",2);
            else
            {
                if (!table) { Use("crafting_table",1); table=true; }
                Use("stick",2);
                Use(id=="wooden_pickaxe" ? wood+"_planks" : "cobblestone",3);
            }
            Add(id,n);
        }
        Assert.That(inventory.GetValueOrDefault("stone_pickaxe"),Is.EqualTo(1));
        Assert.That(logs,Is.EqualTo(3));
    }

    [Test]
    public void DiamondPreviewRequiresEachToolBeforeItsOre()
    {
        var plan = new HtnTaskLibrary().DecomposeCraftItem("diamond_pickaxe",1,new WorldState());
        var trace = plan.Select(a => a.Arguments.GetValueOrDefault("block") ??
            a.Arguments.GetValueOrDefault("item")).ToList();
        foreach (var (tool,block) in new[] { ("wooden_pickaxe","stone"), ("stone_pickaxe","iron_ore"), ("iron_pickaxe","diamond_ore") })
        {
            Assert.That(trace.IndexOf(tool),Is.GreaterThanOrEqualTo(0));
            Assert.That(trace.IndexOf(block),Is.GreaterThan(trace.IndexOf(tool)));
        }
    }

    [TestCase("iron_ore",2)]
    [TestCase("diamond_ore",3)]
    [TestCase("obsidian",4)]
    public void OreTiers(string block,int tier) =>
        Assert.That(ToolRequirements.RequiredPickaxeLevel(block), Is.EqualTo(tier));
}
