namespace Agent.Planning;

using Agent.Core;

// A preview accounts for consumed ingredients. Execution takes one step at a
// time so the next decision sees the actual drops, wood species and station.
internal sealed class PickaxePlan(WorldState state)
{
    private readonly Dictionary<string,int> stock = new(state.Inventory);
    private readonly List<ActionData> steps = [];
    private bool table = state.Inventory.GetValueOrDefault("crafting_table") > 0 ||
        string.Equals(state.Facts.GetValueOrDefault("nearTable")?.ToString(), "true", StringComparison.OrdinalIgnoreCase);

    public static bool Supports(string item) => item is "wooden_pickaxe" or "stone_pickaxe" or "iron_pickaxe" or "diamond_pickaxe";

    public IReadOnlyList<ActionData> Build(string item, int count)
    {
        Make(item, count);
        steps.Add(ActionFactory.Create("GetStatus"));
        return steps;
    }

    private int Have(string id) => stock.GetValueOrDefault(id);
    private void Add(string id, int amount) => stock[id] = Have(id) + amount;
    private void Craft(string item, int count)
    {
        steps.Add(ActionFactory.Create("CraftItem", ("item",item), ("count",count)));
        Add(item,count);
    }

    private void Mine(string block, string drop, int count)
    {
        steps.Add(ActionFactory.Create("MineBlock", ("block",block), ("count",count)));
        Add(drop,count);
    }

    private void UsePlanks(int count)
    {
        var wood = stock.Keys.Where(k => k.EndsWith("_log") || k.EndsWith("_planks"))
            .Select(k => k[..k.LastIndexOf('_')]).Distinct()
            .OrderByDescending(w => Have(w+"_planks") >= count)
            .ThenByDescending(w => Have(w+"_planks")+4*Have(w+"_log"))
            .FirstOrDefault() ?? "oak";
        var planks = wood+"_planks";
        var log = wood+"_log";
        int logs = Math.Max(0,(count-Have(planks)+3)/4);
        if (logs > Have(log)) Mine("#logs",log,logs-Have(log));
        if (logs > 0)
        {
            Add(log,-logs);
            Craft(planks,logs*4);
        }
        Add(planks,-count);
    }

    private void Make(string tool, int count)
    {
        var material = tool switch
        {
            "wooden_pickaxe" => "planks", "stone_pickaxe" => "cobblestone",
            "iron_pickaxe" => "iron_ingot", "diamond_pickaxe" => "diamond",
            _ => throw new ArgumentException("Unsupported pickaxe",nameof(tool))
        };
        int heads = checked(3*count);
        int missing = heads-Have(material);
        if (material != "planks" && missing > 0)
        {
            var source = material switch { "cobblestone"=>"stone", "diamond"=>"diamond_ore", _=>"iron_ore" };
            int ore = Have("iron_ore")+Have("raw_iron")+Have("deepslate_iron_ore");
            int toMine = material == "iron_ingot" ? Math.Max(0,missing-ore) : missing;
            if (toMine > 0)
            {
                var required = ToolRequirements.RequiredPickaxeLevel(source);
                if (ToolRequirements.PickaxeLevel(stock) < required)
                    Make(ToolRequirements.PickaxeForLevel(required),1);
                Mine(source,material == "iron_ingot" ? source : material,toMine);
            }
            if (material == "iron_ingot")
            {
                var coal = (missing+7)/8;
                if (Have("coal") < coal)
                {
                    if (ToolRequirements.PickaxeLevel(stock)<1) Make("wooden_pickaxe",1);
                    Mine("coal_ore","coal",coal-Have("coal"));
                }
                var input = Have("raw_iron")>0 ? "raw_iron" : Have("iron_ore")>0 ? "iron_ore" : "deepslate_iron_ore";
                steps.Add(ActionFactory.Create("SmeltItem",("item",input),("count",Math.Min(missing,Have(input))),("fuel","coal")));
                Add(material,missing);
            }
        }
        if (!table)
        {
            UsePlanks(4);
            Craft("crafting_table",1);
            table = true;
        }
        int batches = (count*2-Have("stick")+3)/4;
        if (batches>0)
        {
            UsePlanks(batches*2);
            Craft("stick",batches*4);
        }
        Add("stick",-2*count);
        if (material == "planks") UsePlanks(heads);
        else Add(material,-heads);
        Craft(tool,count);
    }
}
