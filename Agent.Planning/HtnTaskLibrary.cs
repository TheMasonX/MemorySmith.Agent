namespace Agent.Planning;

using Agent.Construction;
using Agent.Core;
using Agent.Planning.Goals;
using Microsoft.Extensions.Logging;
using System.Text.Json;

/// <summary>
/// Decomposes a compound HTN task into a sequence of atomic <see cref="ActionData"/> items
/// given optional string parameters and the current <see cref="WorldState"/>.
/// </summary>
public delegate IReadOnlyList<ActionData> TaskDecomposer(
    string[] parameters, WorldState state);

/// <summary>
/// Registry of named HTN task decompositions.
///
/// Sprint 9 A3: DecomposeBuild reads auto-origin from WorldState.Facts (via BuildFactKeys).
/// Sprint 10 D3: BuildCraftingChain uses GroupBy to merge duplicate blueprint materials.
/// Sprint 10 B4: Expanded CraftingChainOrder with more tools and plank variants.
/// Sprint 10 B2: DecomposeBuild reads checkpoint and resumes from last placed block.
/// Sprint 11 B1-v2: DecomposeBuild accepts a requireOrigin flag.
/// Sprint 13 D2: TryGetIntFact now handles JsonElement values (from JSON deserialization).
/// Sprint 13: Added DecomposeCraftItem for CraftItemGoal decomposition.
/// Sprint 14 P0: DecomposeCraftItem pre-gathers iron ingots (iron tools) and cobblestone (stone tools).
/// Sprint 14 P1a: DirectMineBlocks now delegates to CommonMinecraftBlocks.DirectMineBlocks.
/// Sprint 16 D3-S15: Extracted crafting-table bootstrap into AddCraftingTableIfNeeded helper.
/// Sprint 36 P0-C: DecomposeBuild retry gated on SearchedRadius &lt; FlatAreaRetryRadius (48).
/// Sprint 38 P0-A: GetStatus removed from GatherItemDecompose.
/// </summary>
public sealed class HtnTaskLibrary
{
    private readonly ILogger<HtnTaskLibrary>? _logger;

    public HtnTaskLibrary(ILogger<HtnTaskLibrary>? logger = null)
    {
        _logger = logger;
        _methods = new Dictionary<string, TaskDecomposer>(StringComparer.OrdinalIgnoreCase)
        {
            ["GatherWood"]      = GatherWoodDecompose,
            ["FindTree"]        = FindTreeDecompose,
            ["MineWood"]        = MineWoodDecompose,
            ["Collect"]         = CollectDecompose,
            ["SurviveNight"]    = SurviveNightDecompose,
            ["FindShelter"]     = FindShelterDecompose,
            ["LightArea"]       = LightAreaDecompose,
            ["WaitForSunrise"]  = WaitDecompose,
            ["Wander"]          = WanderDecompose,
            ["Explore"]         = ExploreDecompose,
            ["FindFlatArea"]    = FindFlatAreaDecompose,
        };
    }

    // ── Crafting constants ────────────────────────────────────────────────────

    /// <summary>Vanilla: 1 stick + 1 coal -> 4 torches.</summary>
    private const int TorchesPerCraft = 4;

    /// <summary>Vanilla: 1 log -> 4 planks.</summary>
    private const int PlanksPerLog = 4;

    /// <summary>
    /// Maps plank item IDs to their source log item IDs for raw-material prerequisite
    /// gathering before crafting. Used by <see cref="EmitCraftIfNeeded"/> to ensure
    /// logs are mined before planks are crafted in the build crafting chain.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> PlankToLogMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["oak_planks"]       = "oak_log",
        ["birch_planks"]     = "birch_log",
        ["spruce_planks"]    = "spruce_log",
        ["dark_oak_planks"]  = "dark_oak_log",
        ["jungle_planks"]    = "jungle_log",
        ["acacia_planks"]    = "acacia_log",
        ["mangrove_planks"]  = "mangrove_log",
        ["cherry_planks"]    = "cherry_log",
    };

    /// <summary>Radius passed to FindFlatArea when DecomposeBuild has no origin set.</summary>
    private const int PreflightFlatAreaRadius = 30;

    /// <summary>Minimum qualifying flat area (cells) passed to FindFlatArea during preflight.</summary>
    private const int PreflightFlatAreaMin = 25;

    /// <summary>
    /// Sprint 36 P0-C: Retry radius for FindFlatArea when the initial scan at
    /// <see cref="PreflightFlatAreaRadius"/> returned area=0. Matches the JS
    /// FLAT_AREA_RETRY_RADIUS = 48 constant in MineflayerAdapter/index.js.
    /// Used as the gate condition — if the last search was at this radius or
    /// larger and found nothing, no further retry is emitted (prevents infinite loops).
    /// </summary>
    private const int FlatAreaRetryRadius = 48;

    private static readonly ItemSpec OakLogSpec = new()
    {
        ItemId          = "oak_log",
        DisplayName     = "Oak Log",
        SourceBlocks    = ["oak_log", "birch_log", "spruce_log",
                           "dark_oak_log", "jungle_log", "acacia_log", "cherry_log"],
        RequiresSmelting = false,
        MinHarvestLevel  = 0,
    };

    /// <summary>
    /// Blocks the bot can mine directly (no crafting required).
    /// Delegates to <see cref="CommonMinecraftBlocks.DirectMineBlocks"/> — single source of truth.
    /// Sprint 14 P1a: was a private copy; now shared with GoalFactory.
    /// </summary>
    private static HashSet<string> DirectMineBlocks => CommonMinecraftBlocks.DirectMineBlocks;

    // Sprint 10 B4: expanded crafting chain.
    private static readonly IReadOnlyList<string> CraftingChainOrder =
    [
        "oak_planks", "birch_planks", "spruce_planks", "dark_oak_planks",
        "jungle_planks", "acacia_planks", "mangrove_planks", "cherry_planks",
        "crafting_table", "stick",
        "oak_slab", "oak_stairs", "oak_door", "oak_fence", "oak_fence_gate", "chest",
        "wooden_pickaxe", "wooden_axe", "wooden_shovel",
        "stone_pickaxe", "stone_axe", "stone_shovel", "stone_sword",
    ];

    // Items in CraftingChainOrder that require a crafting table.
    private static readonly HashSet<string> RequiresCraftingTable = new(StringComparer.OrdinalIgnoreCase)
    {
        "oak_slab", "oak_stairs", "oak_door", "oak_fence", "oak_fence_gate",
        "chest", "wooden_pickaxe", "wooden_axe", "wooden_shovel",
        "stone_pickaxe", "stone_axe", "stone_shovel", "stone_sword",
        // Iron tools also require a crafting table
        "iron_pickaxe", "iron_axe", "iron_shovel", "iron_sword", "iron_hoe",
        "iron_helmet", "iron_chestplate", "iron_leggings", "iron_boots",
    };

    /// <summary>
    /// Iron ingots required to craft each iron tool or armour piece.
    /// Sprint 14 P0: used by DecomposeCraftItem to pre-gather iron before crafting.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> IronIngotRequirements =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["iron_pickaxe"]    = 3,
        ["iron_axe"]        = 3,
        ["iron_shovel"]     = 1,
        ["iron_sword"]      = 2,
        ["iron_hoe"]        = 2,
        ["iron_helmet"]     = 5,
        ["iron_chestplate"] = 8,
        ["iron_leggings"]   = 7,
        ["iron_boots"]      = 4,
    };

    /// <summary>
    /// Cobblestone required to craft each stone tool.
    /// Sprint 14 P0: used by DecomposeCraftItem to pre-gather cobblestone before crafting.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> CobblestoneRequirements =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["stone_pickaxe"] = 3,
        ["stone_axe"]     = 3,
        ["stone_shovel"]  = 1,
        ["stone_sword"]   = 2,
        ["stone_hoe"]     = 2,
    };

    private readonly Dictionary<string, TaskDecomposer> _methods;

    public bool HasTask(string taskName) => _methods.ContainsKey(taskName);

    public IReadOnlyList<ActionData> Decompose(
        string taskName, string[] parameters, WorldState state)
    {
        if (!_methods.TryGetValue(taskName, out var decompose))
            throw new InvalidOperationException(
                $"No decomposition registered for task '{taskName}'. " +
                "Add a method to HtnTaskLibrary or use the LLM fallback.");
        return decompose(parameters, state);
    }

    public IReadOnlyList<ActionData> DecomposeGatherItem(
        ItemSpec spec, string[] parameters, WorldState state) =>
        GatherItemDecompose(spec, parameters, state);

    /// <summary>
    /// Decomposes a <see cref="Goals.CraftItemGoal"/> into a sequence of prerequisite
    /// and crafting actions.
    ///
    /// Sprint 13: first implementation — ensures a crafting table is present for
    /// table-requiring recipes.
    ///
    /// Sprint 14 P0: pre-gathers materials before attempting the craft.
    /// - Iron tools: mines iron_ore and smelts to iron_ingots if inventory is short.
    /// - Stone tools: mines cobblestone if inventory is short.
    /// - Crafting table: mines oak_log and crafts planks/table if none in inventory.
    ///
    /// Sprint 16 D3-S15: crafting-table bootstrap extracted to
    /// <see cref="AddCraftingTableIfNeeded"/> so it is visually distinct from
    /// material pre-gather (iron_ore, cobblestone). The MineBlock(oak_log) emitted
    /// by that helper is for the TABLE prerequisite, not for the item being crafted.
    /// </summary>
    public IReadOnlyList<ActionData> DecomposeCraftItem(
        string itemId, int count, WorldState state)
    {
        // Sprint 57 Wave D: creative mode — craft items are available via /give.
        // Skip the entire pre-gather + craft pipeline; just give the item.
        if (state.IsCreativeMode)
        {
            return [ActionFactory.Create("Chat", ("message", $"/give @s {itemId} {count}"))];
        }

        var actions = new List<ActionData>();

        if (PickaxePlan.Supports(itemId)) return new PickaxePlan(state).Build(itemId,count);

        // ── Pre-gather iron ingots for iron tools ─────────────────────────────
        if (IronIngotRequirements.TryGetValue(itemId, out var ingotCount))
        {
            var haveIngots = state.Inventory.GetValueOrDefault("iron_ingot");
            var needIngots = (ingotCount * count) - haveIngots; // TSK-0112: scale by count
            if (needIngots > 0)
            {
                var haveOre  = state.Inventory.GetValueOrDefault("iron_ore")
                             + state.Inventory.GetValueOrDefault("deepslate_iron_ore");
                var needOre  = Math.Max(0, needIngots - haveOre);
                if (needOre > 0)
                {
                    actions.Add(ActionFactory.Create("Wander",
                        ("radius", (object?)30), ("maxDistanceFromSpawn", (object?)150)));
                    actions.Add(ActionFactory.Create("MineBlock",
                        ("block", "iron_ore"), ("count", (object?)needOre)));
                }

                // Sprint 15 P0: ensure coal is available before smelting.
                // 1 coal smelts up to 8 items; use ceiling(needIngots/8) coal.
                var coalNeeded = Math.Max(1, (needIngots + 7) / 8);
                var haveCoal   = state.Inventory.GetValueOrDefault("coal");
                if (haveCoal < coalNeeded)
                {
                    var coalToMine = coalNeeded - haveCoal;
                    actions.Add(ActionFactory.Create("MineBlock",
                        ("block", "coal_ore"), ("count", (object?)coalToMine)));
                }

                actions.Add(ActionFactory.Create("SmeltItem",
                    ("item", "iron_ore"), ("count", (object?)needIngots), ("fuel", "coal")));
            }
        }

        // ── Pre-gather cobblestone for stone tools ────────────────────────────
        if (CobblestoneRequirements.TryGetValue(itemId, out var cobbleCount))
        {
            var haveCobble = state.Inventory.GetValueOrDefault("cobblestone");
            var needCobble = (cobbleCount * count) - haveCobble; // TSK-0112: scale by count
            if (needCobble > 0)
            {
                actions.Add(ActionFactory.Create("MineBlock",
                    ("block", "stone"), ("count", (object?)needCobble)));
            }
        }

        // ── Pre-gather logs for plank items ───────────────────────────────────
        // TSK-0020: when the target item is planks, ensure enough logs are available.
        // 1 log = 4 planks; mine logs first if inventory is short.
        if (PlankToLogMap.TryGetValue(itemId, out var logType))
        {
            var logsNeeded = (count + PlanksPerLog - 1) / PlanksPerLog;
            var haveLogs = state.Inventory.GetValueOrDefault(logType);
            var logsToMine = logsNeeded - haveLogs;
            if (logsToMine > 0)
            {
                actions.Add(ActionFactory.Create("MineBlock",
                    ("block", logType), ("count", (object?)logsToMine)));
            }
        }

        // ── Ensure crafting table is available (Sprint 16: extracted helper) ──
        // Note: any MineBlock(oak_log) emitted here is for the TABLE PREREQUISITE,
        // not for the item being crafted. See AddCraftingTableIfNeeded for rationale.
        AddCraftingTableIfNeeded(itemId, state, actions);

        // ── The craft ─────────────────────────────────────────────────────────
        // Materials should now be in inventory; CraftItemTool returns failure if not.
        actions.Add(ActionFactory.Create("CraftItem", ("item", itemId), ("count", (object?)count)));
        actions.Add(ActionFactory.Create("GetStatus"));
        return actions;
    }

    /// <summary>
    /// Sprint 44 (TSK-0079): Decomposes a <see cref="Goals.SmeltGoal"/> into a sequence
    /// of prerequisite and smelting actions.
    ///
    /// Previously, smelt intents were routed through <c>DecomposeCraftItem</c>, which
    /// emitted <c>CraftItem</c> actions — never exercising the adapter's dedicated
    /// <c>case 'smelt':</c> handler. This method emits <c>SmeltItem</c> actions.
    ///
    /// Pre-gathers fuel (coal) and ensures the input item is available before smelting.
    /// The adapter's smelt handler handles furnace interaction and item output.
    /// </summary>
    public IReadOnlyList<ActionData> DecomposeSmeltItem(
        string inputItem, int count, WorldState state)
    {
        // Sprint 57 Wave D: creative mode — smelted items are available via /give.
        // Skip the pre-gather + smelt pipeline; just give the item.
        if (state.IsCreativeMode)
        {
            return [ActionFactory.Create("Chat", ("message", $"/give @s {SmeltableMapping.GetOutput(inputItem)} {count}"))];
        }

        var actions = new List<ActionData>();

        // Sprint 44: pre-gather fuel (coal) — 1 coal smelts up to 8 items.
        var coalNeeded = Math.Max(1, (count + 7) / 8);
        var haveCoal   = state.Inventory.GetValueOrDefault("coal");
        if (haveCoal < coalNeeded)
        {
            var coalToMine = coalNeeded - haveCoal;
            actions.Add(ActionFactory.Create("MineBlock",
                ("block", "coal_ore"), ("count", (object?)coalToMine)));
        }

        // Sprint 44: pre-gather the input item if it's a mineable block.
        // TSK-0082: uses shared SmeltableMapping instead of inline switch.
        var inputBlock = SmeltableMapping.GetInputBlock(inputItem);

        var haveInput = state.Inventory.GetValueOrDefault(inputBlock);
        var needInput = count - haveInput;
        if (needInput > 0 && IsMineableBlock(inputBlock))
        {
            actions.Add(ActionFactory.Create("MineBlock",
                ("block", inputBlock), ("count", (object?)needInput)));
        }

        // Sprint 44: the actual smelt action.
        actions.Add(ActionFactory.Create("SmeltItem",
            ("item", inputBlock), ("count", (object?)count), ("fuel", "coal")));
        actions.Add(ActionFactory.Create("GetStatus"));
        return actions;
    }

    /// <summary>
    /// Sprint 44 (TSK-0079): Returns true if the given block ID can be mined directly.
    /// </summary>
    private static bool IsMineableBlock(string block)
    {
        if (DirectMineBlocks.Contains(block)) return true;
        return SmeltableMapping.IsSmeltableMineableBlock(block);
    }

    /// <summary>
    /// Emits the minimum actions needed to bootstrap a crafting table into the bot's
    /// inventory before crafting <paramref name="itemId"/>.
    ///
    /// A crafting table is needed when <paramref name="itemId"/> is in
    /// <see cref="RequiresCraftingTable"/> and the bot's inventory shows zero tables.
    ///
    /// Steps emitted (each guarded against unnecessary work):
    /// <list type="number">
    ///   <item><c>MineBlock(oak_log, 1)</c>   — only when oak_log == 0 AND oak_planks &lt; 4</item>
    ///   <item><c>CraftItem(oak_planks, 4)</c> — only when oak_planks &lt; 4</item>
    ///   <item><c>CraftItem(crafting_table, 1)</c> — always (pre-condition: crafting_table == 0)</item>
    /// </list>
    ///
    /// <b>This is a separate concern from material pre-gather</b> (iron_ore, cobblestone).
    /// It bootstraps the <em>tool needed for the craft</em>, not the material being crafted.
    ///
    /// Sprint 16 D3-S15: extracted from the body of <see cref="DecomposeCraftItem"/> so that
    /// the MineBlock(oak_log) emitted here is clearly labelled as a table prerequisite
    /// and not mistaken for an iron/stone material pre-gather step.
    /// </summary>
    private static void AddCraftingTableIfNeeded(string itemId, WorldState state, List<ActionData> actions)
    {
        if (!RequiresCraftingTable.Contains(itemId)) return;
        if (state.Inventory.GetValueOrDefault("crafting_table") > 0) return;

        // Need 4 oak_planks for the table; planks need 1 oak_log each.
        if (state.Inventory.GetValueOrDefault("oak_planks") < 4)
        {
            if (state.Inventory.GetValueOrDefault("oak_log") < 1)
                actions.Add(ActionFactory.Create("MineBlock", ("block", "oak_log"), ("count", (object?)1)));
            actions.Add(ActionFactory.Create("CraftItem", ("item", "oak_planks"), ("count", (object?)4)));
        }
        actions.Add(ActionFactory.Create("CraftItem", ("item", "crafting_table"), ("count", (object?)1)));
    }

    /// <summary>
    /// Decomposes a <see cref="Goals.BuildGoal"/> into a phased action plan.
    ///
    /// Sprint 11 B1-v2: accepts <paramref name="requireOrigin"/> — when true and no valid
    /// origin is resolvable, returns a single FindFlatArea action.
    /// Sprint 10 B2: resumes from checkpoint.
    /// Sprint 36 P0-C: retry gated on SearchedRadius &lt; FlatAreaRetryRadius.
    /// TSK-0107: accepts <see cref="BuildOrigin"/> value object instead of raw
    /// <c>int originX/originY/originZ</c>. Uses nullable <see cref="BuildOrigin"/> to
    /// distinguish "no origin supplied" (null) from "origin at (0,0,0)" (Explicit).
    /// The sentinel <c>(0,0,0) == missing</c> pattern is eliminated.
    /// </summary>
    public IReadOnlyList<ActionData> DecomposeBuild(
        Blueprint blueprint,
        IReadOnlyList<PlacementBlock> blocks,
        BuildOrigin? origin,
        WorldState state,
        bool requireOrigin = false)
    {
        // TSK-0107: resolve coordinates from BuildOrigin, using Source to distinguish
        // explicit origin from missing (eliminates the (0,0,0) sentinel ambiguity).
        // - Explicit origin: use coordinates as-is, even if all zero.
        // - Non-explicit origin with non-zero coords: caller resolved them, use verbatim.
        // - Non-explicit origin with all-zero coords: same as null — fall back to shared
        //   auto-origin facts. This preserves backward compatibility for direct test
        //   callers that pass (0,0,0) with AutoScanned to mean "resolve from facts".
        // - Null origin: try auto-origin facts from world state, defaulting to (0,0,0).
        int originX, originY, originZ;
        if (origin is not null && origin.Source == BuildOriginSource.Explicit)
        {
            originX = origin.X;
            originY = origin.Y;
            originZ = origin.Z;
        }
        else if (origin is not null && (origin.X != 0 || origin.Y != 0 || origin.Z != 0))
        {
            // Non-zero, non-explicit origin: caller resolved coordinates (e.g. from
            // blueprint-specific facts). Use verbatim without ResolveAutoOrigin overlay.
            originX = origin.X;
            originY = origin.Y;
            originZ = origin.Z;
        }
        else
        {
            // Null or all-zero origin: try auto-origin facts from world state.
            originX = 0; originY = 0; originZ = 0;
            ResolveAutoOrigin(state, ref originX, ref originY, ref originZ);
        }

        // Sprint 37: when requireOrigin is true, check if we already have an
        // auto-detected flat area. If not, emit FindFlatArea (with scanOrigin when
        // explicit coords were given, or auto-detect centered on bot when missing).
        // TSK-0107: sentinel eliminated — explicit origin at (0,0,0) is no longer
        // conflated with "no origin supplied" thanks to BuildOriginSource.Explicit.
        if (requireOrigin && originX == 0 && originY == 0 && originZ == 0
            && origin?.Source != BuildOriginSource.Explicit)
        {
            var lastAreaStr = state.Facts.TryGetValue(BuildFactKeys.LastFlatArea, out var la) ? la : null;
            var lastArea = lastAreaStr is string las && int.TryParse(las, out var parsed) ? parsed : -1;

            // Sprint 36 P0-C: gate retry on SearchedRadius < FlatAreaRetryRadius.
            // Previously the retry always fired when area=0, even after searching at
            // FlatAreaRetryRadius — creating an infinite retry loop. Now we only retry
            // if the last search used a smaller radius than the maximum retry radius.
            // FlatAreaRetryRadius = 48 matches the JS FLAT_AREA_RETRY_RADIUS constant.
            if (lastArea == 0)
            {
                var searchedRadiusStr = state.Facts.TryGetValue(
                    "event:FlatAreaFound:SearchedRadius", out var sr) ? sr : null;
                var lastSearchedRadius = searchedRadiusStr is string srs
                    && int.TryParse(srs, out var parsedR) ? parsedR : 0;

                if (lastSearchedRadius >= FlatAreaRetryRadius)
                {
                    // Already searched at or beyond max retry radius and still found nothing.
                    // Return empty plan — goal will fail via the consecutive-failures counter.
                    return Array.Empty<ActionData>();
                }
            }

            // Sprint 19: expand search radius if the last scan returned area=0.
            // Sprint 36 P0-C: only reached when SearchedRadius < FlatAreaRetryRadius.
            var searchRadius = lastArea == 0 ? FlatAreaRetryRadius : PreflightFlatAreaRadius;

            return [ActionFactory.Create("FindFlatArea",
                ("radius", (object?)searchRadius),
                ("minFlatArea", (object?)PreflightFlatAreaMin))];
        }

        var actions = new List<ActionData>();

        var executor     = new BlueprintExecutor();
        var blockActions = executor.Execute(blocks, originX, originY, originZ);
        if (!state.IsCreativeMode)
        {
            var materials = blueprint.Materials
                .GroupBy(m => m.Block, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Sum(m => m.Quantity), StringComparer.OrdinalIgnoreCase);

            // A confirmed cell has consumed its material. Do not craft or mine
            // a replacement every time the remaining structure is replanned.
            for (var index = 0; index < blockActions.Count; index++)
            {
                if (state.Facts.GetValueOrDefault(BuildFactKeys.BlockStatus(blueprint.Name, index))?.ToString()
                    != BuildFactKeys.BlockStatusPlaced) continue;
                if (blockActions[index].Arguments["material"] is string material
                    && materials.TryGetValue(material, out var required) && required > 0)
                    materials[material] = required - 1;
            }

            // Crafted planks consume raw logs. Without mining them here the CraftItem
            // for planks fails with "missing oak_log" and the build replans forever.
            AddLogsForPlankShortfall(materials, state);

            foreach (var (block, quantity) in materials)
            {
                if (!DirectMineBlocks.Contains(block)) continue;
                var have   = state.Inventory.GetValueOrDefault(block);
                var needed = quantity - have;
                if (needed <= 0) continue;
                actions.Add(ActionFactory.Create("Wander", ("radius", (object?)30), ("maxDistanceFromSpawn", (object?)150)));
                actions.Add(ActionFactory.Create("MineBlock", ("block", block), ("count", (object?)needed)));
            }

            var torchEntry = materials.TryGetValue("torch", out var tq) ? (int?)tq : null;
            if (torchEntry is not null)
            {
                var torchNeeded = torchEntry.Value - state.Inventory.GetValueOrDefault("torch");
                if (torchNeeded > 0)
                {
                    var coalNeeded = Math.Max(1, (torchNeeded + TorchesPerCraft - 1) / TorchesPerCraft);
                    var haveCoal   = state.Inventory.GetValueOrDefault("coal");
                    if (haveCoal < coalNeeded)
                    {
                        actions.Add(ActionFactory.Create("MineBlock", ("block", "coal_ore"), ("count", (object?)(coalNeeded - haveCoal))));
                    }
                }
            }

            if (materials.TryGetValue("iron_ingot", out var ironNeeded))
            {
                var haveIron = state.Inventory.GetValueOrDefault("iron_ingot");
                var toSmelt  = ironNeeded - haveIron;
                if (toSmelt > 0)
                {
                    actions.Add(ActionFactory.Create("MineBlock", ("block", "iron_ore"), ("count", (object?)toSmelt)));
                    actions.Add(ActionFactory.Create("SmeltItem", ("item", "iron_ore"), ("count", (object?)toSmelt), ("fuel", "coal")));
                }
            }

            actions.AddRange(BuildCraftingChain(blueprint, materials, state,
                hasTorch: torchEntry is not null, torchNeeded: torchEntry ?? 0));
        }

        // TSK-0121: NO MoveTo(origin) — adapter navigates to each target via pathfinder.goto() before placing
        // TSK-0125: per-block status filtering replaces linear checkpoint.

        // Previously skipped cells are queued after untried cells. Otherwise an early
        // occupied cell is retried first every cycle and the rest of the structure never starts.
        var skippedPlaceActions = new List<ActionData>();
        for (int i = 0; i < blockActions.Count; i++)
        {
            // TSK-0125: skip blocks already marked as placed
            var statusKey = BuildFactKeys.BlockStatus(blueprint.Name, i);
            state.Facts.TryGetValue(statusKey, out var statusVal);
            var status = statusVal?.ToString();
            if (status == BuildFactKeys.BlockStatusPlaced)
                continue;

            var placeAction = blockActions[i];

            // The adapter can step aside. Dropping the occupied cell here
            // leaves the final block permanently unreachable by the planner.
            placeAction.Context[BuildFactKeys.PlaceBlockProgressBlueprintId] = blueprint.Name;
            placeAction.Context[BuildFactKeys.PlaceBlockProgressBlockIndex]  = i;
            if (status == BuildFactKeys.BlockStatusSkipped)
                skippedPlaceActions.Add(placeAction);
            else
                actions.Add(placeAction);
        }
        actions.AddRange(skippedPlaceActions);

        actions.Add(ActionFactory.Create("GetStatus"));
        return actions;
    }

    // ── Auto-origin resolution ────────────────────────────────────────────────

    /// <summary>
    /// Adds the raw log count needed to craft any plank shortfall to the log requirement,
    /// so the mining loop collects logs before the plank CraftItem is emitted.
    /// </summary>
    private static void AddLogsForPlankShortfall(
        Dictionary<string, int> materials,
        WorldState state)
    {
        foreach (var plank in materials.Keys.Where(PlankToLogMap.ContainsKey).ToList())
        {
            var plankShortfall = materials[plank] - state.Inventory.GetValueOrDefault(plank);
            if (plankShortfall <= 0) continue;

            var logsForPlanks = (plankShortfall + PlanksPerLog - 1) / PlanksPerLog;
            var logType = PlankToLogMap[plank];
            materials[logType] = materials.GetValueOrDefault(logType) + logsForPlanks;
        }
    }

    private static void ResolveAutoOrigin(WorldState state, ref int x, ref int y, ref int z)
    {
        if (TryGetIntFact(state, BuildFactKeys.AutoOriginX, out var ax)) x = ax;
        if (TryGetIntFact(state, BuildFactKeys.AutoOriginY, out var ay)) y = ay;
        if (TryGetIntFact(state, BuildFactKeys.AutoOriginZ, out var az)) z = az;
    }

    /// <summary>
    /// Reads an integer from <see cref="WorldState.Facts"/>, handling the common
    /// boxed types stored by different code paths.
    ///
    /// Sprint 13 D2: added <see cref="JsonElement"/> branch so checkpoint facts
    /// that arrive via JSON deserialization (e.g. from a saved state payload)
    /// are coerced correctly instead of silently returning false.
    /// </summary>
    private static bool TryGetIntFact(WorldState state, string key, out int result)
    {
        result = 0;
        if (!state.Facts.TryGetValue(key, out var v)) return false;
        return v switch
        {
            int i    => (result = i)      != int.MinValue,
            long l   => (result = (int)l) != int.MinValue,
            double d => (result = (int)d) != int.MinValue,
            string s => int.TryParse(s, out result),
            // Sprint 13 D2: JsonElement values from deserialized state payloads
            JsonElement je when je.ValueKind == JsonValueKind.Number => je.TryGetInt32(out result),
            _        => false,
        };
    }

    // ── Crafting chain helper ─────────────────────────────────────────────────

    private static IReadOnlyList<ActionData> BuildCraftingChain(
        Blueprint blueprint,
        IReadOnlyDictionary<string, int> materials,
        WorldState state,
        bool hasTorch,
        int torchNeeded)
    {
        var actions = new List<ActionData>();

        bool anyTableRequired = materials.Keys.Any(RequiresCraftingTable.Contains);
        if (anyTableRequired
            && !materials.ContainsKey("crafting_table")
            && state.Inventory.GetValueOrDefault("crafting_table") == 0)
        {
            actions.Add(ActionFactory.Create("CraftItem", ("item", "crafting_table"), ("count", (object?)1)));
        }

        foreach (var item in CraftingChainOrder)
            EmitCraftIfNeeded(item, materials, state, actions);

        if (hasTorch && torchNeeded > 0)
        {
            var needed = torchNeeded - state.Inventory.GetValueOrDefault("torch");
            if (needed > 0)
            {
                var sticksNeeded = Math.Max(1, (needed + TorchesPerCraft - 1) / TorchesPerCraft);
                var haveSticks   = state.Inventory.GetValueOrDefault("stick");
                if (haveSticks < sticksNeeded)
                    actions.Add(ActionFactory.Create("CraftItem", ("item", "stick"), ("count", (object?)(sticksNeeded - haveSticks))));
                actions.Add(ActionFactory.Create("CraftItem", ("item", "torch"), ("count", (object?)needed)));
            }
        }

        return actions;
    }

    private static void EmitCraftIfNeeded(
        string item,
        IReadOnlyDictionary<string, int> materials,
        WorldState state,
        List<ActionData> actions)
    {
        if (!materials.TryGetValue(item, out var needed)) return;
        var have    = state.Inventory.GetValueOrDefault(item);
        var toCraft = needed - have;
        if (toCraft <= 0) return;

        // BuildGoal decomposition should stay on the crafting path for crafted
        // prerequisites. It should not emit mining actions for those items;
        // explicit craft goals remain responsible for any raw-material pre-gather.
        actions.Add(ActionFactory.Create("CraftItem", ("item", item), ("count", (object?)toCraft)));
    }

    // ── Decomposers ───────────────────────────────────────────────────────────

    private static IReadOnlyList<ActionData> GatherWoodDecompose(
        string[] parameters, WorldState state) =>
        GatherItemDecompose(OakLogSpec, parameters, state);

    /// <summary>
    /// Sprint 19: Wander is now conditional on a recent BlockNotFound for one of this
    /// spec's source blocks. The JS adapter's <c>bot.findBlock({maxDistance:64})</c> already
    /// locates the nearest matching block — wandering BEFORE mining just moves the bot
    /// away from resources it could mine locally. Default plan: SearchMemory → MineBlock
    /// → GetStatus (3 actions). Wander is inserted only when the WorldState indicates
    /// the bot failed to find the target block on a previous cycle.
    ///
    /// TSK-0021 enhancement: progressive wander radius — each consecutive BlockNotFound
    /// for a source block increases the wander radius (40 → 80 → 120) so the bot
    /// searches further on each retry. After 3 failures, all source variants are tried
    /// with an expanded radius search.
    /// </summary>
    private static IReadOnlyList<ActionData> GatherItemDecompose(
        ItemSpec spec, string[] parameters, WorldState state)
    {
        var count = parameters.Length > 0 && int.TryParse(parameters[0], out var c) ? c : 10;

        // Sprint 57 Wave D: creative mode — use /give instead of mining.
        // Mining in creative drops nothing, so gather/craft/smelt goals that emit
        // MineBlock actions never complete. This guard routes to /give which works
        // in both creative and survival (if OP).
        if (state.IsCreativeMode)
        {
            var itemId = spec.ItemId ?? spec.SourceBlocks.FirstOrDefault() ?? "stone";
            return [ActionFactory.Create("Chat", ("message", $"/give @s {itemId} {count}"))];
        }

        var actions = new List<ActionData>
        {
        };

        // TSK-0021: progressive wander — check if any source block was recently not found
        // and track the failure count to increase search radius.
        var blockNotFound = false;
        string? missedBlockType = null;
        foreach (var block in spec.SourceBlocks)
        {
            if (state.Facts.TryGetValue($"event:BlockNotFound:Block:{block}", out var _))
            {
                blockNotFound = true;
                missedBlockType = block;
                break;
            }
        }
        // Fallback: check the generic BlockNotFound fact if per-block facts aren't set.
        if (!blockNotFound
            && state.Facts.TryGetValue("event:BlockNotFound:Block", out var lastMissed)
            && lastMissed is string missedStr
            && spec.SourceBlocks.Any(b =>
                string.Equals(b, missedStr, StringComparison.OrdinalIgnoreCase)))
        {
            blockNotFound = true;
            missedBlockType = missedStr;
        }

        if (blockNotFound)
        {
            // Determine failure count from the tracked fact, defaulting to 1.
            var failCount = 1;
            if (missedBlockType is not null
                && state.Facts.TryGetValue($"event:BlockNotFound:Count:{missedBlockType}", out var fc)
                && fc is string fcs && int.TryParse(fcs, out var parsed))
            {
                failCount = parsed;
            }

            // Progressive wander radius: 40 → 80 → 120 based on consecutive failures.
            var wanderRadius = Math.Min(40 + (failCount - 1) * 40, 120);
            var maxDist = Math.Min(100 + (failCount - 1) * 50, 300);
            actions.Add(ActionFactory.Create("Wander", ("radius", (object?)wanderRadius), ("maxDistanceFromSpawn", (object?)maxDist)));
        }

        foreach (var block in spec.SourceBlocks)
            actions.Add(ActionFactory.Create("MineBlock", ("block", block), ("count", (object?)count)));
        // Sprint 38 P0-A: GetStatus removed — inventory truth now comes from
        // ItemCollectedEvent (playerCollect) which fires after each pickup.
        // ApplyStatus replaces the entire inventory snapshot, wiping additive
        // ApplyItemCollected increments. Stale-flag clearing and MineBlock
        // correlation completion are both handled in the BlockMinedEvent handler
        // (added in Sprint 37). Periodic GetStatus for drift reconciliation is
        // triggered separately by the health-check and status-check paths.
        return actions;
    }

    private static IReadOnlyList<ActionData> FindTreeDecompose(string[] _, WorldState state) =>
    [
        ActionFactory.Create("GetStatus"),
    ];

    private static IReadOnlyList<ActionData> MineWoodDecompose(
        string[] parameters, WorldState state)
    {
        var count = parameters.Length > 0 && int.TryParse(parameters[0], out var c) ? c : 10;
        return
        [
            ActionFactory.Create("MineBlock", ("block", "minecraft:oak_log"),   ("count", (object?)count)),
            ActionFactory.Create("MineBlock", ("block", "minecraft:birch_log"), ("count", (object?)count)),
        ];
    }

    private static IReadOnlyList<ActionData> CollectDecompose(
        string[] _, WorldState __) => [ActionFactory.Create("GetStatus")];

    private static IReadOnlyList<ActionData> SurviveNightDecompose(string[] _, WorldState state)
    {
        if (state.GameMode != "survival" || state.IsInventoryStale ||
            state.Facts.GetValueOrDefault("timeOfDay")?.ToString() is not ("day" or "morning" or "dusk" or "night" or "dawn"))
            return [ActionFactory.Create("GetStatus")];

        if (string.Equals(state.Facts.GetValueOrDefault("inShelter")?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            return [ActionFactory.Create("ShelterActivity", ("health", state.Health), ("food", state.Food),
                ("phase", state.Facts.GetValueOrDefault("timeOfDay")), ("inventory", state.Inventory))];

        const int shelterCost = 10;
        var have = state.Inventory.Where(pair => pair.Key is "dirt" or "cobblestone" or "oak_planks" or "birch_planks" or "spruce_planks")
            .Sum(pair => pair.Value);
        if (have >= shelterCost) return [ActionFactory.Create("BuildShelter")];
        var threats = state.Facts.GetValueOrDefault("nearbyHostiles")?.ToString();
        var urgent = state.Health < 14 || threats is not (null or "" or "none") ||
            state.Facts.GetValueOrDefault("timeOfDay")?.ToString() is "dusk" or "night" or "dawn";
        if (urgent)
            return [ActionFactory.Create("BuildShelter", ("digRefuge", true))];
        var logs = state.Inventory.GetValueOrDefault("oak_log");
        if (logs > 0)
            return [ActionFactory.Create("CraftItem", ("item", "oak_planks"), ("count", 4 * Math.Min(logs, (shelterCost - have + 3) / 4)))];
        return [ActionFactory.Create("MineBlock", ("block", "dirt"), ("count", shelterCost - have), ("forShelter", true))];
    }

    private static IReadOnlyList<ActionData> FindShelterDecompose(
        string[] _, WorldState state) =>
    [
        ActionFactory.Create("GetStatus"),
    ];

    private static IReadOnlyList<ActionData> LightAreaDecompose(
        string[] _, WorldState __) => [ActionFactory.Create("GetStatus")];

    private static IReadOnlyList<ActionData> WaitDecompose(
        string[] _, WorldState __) => [ActionFactory.Create("GetStatus")];

    private static IReadOnlyList<ActionData> WanderDecompose(
        string[] parameters, WorldState state)
    {
        var radius  = parameters.Length > 0 && int.TryParse(parameters[0], out var r) ? r : 20;
        var maxDist = parameters.Length > 1 && int.TryParse(parameters[1], out var m) ? m : 100;
        return
        [
            ActionFactory.Create("Wander",    ("radius", (object?)radius), ("maxDistanceFromSpawn", (object?)maxDist)),
            ActionFactory.Create("GetStatus"),
        ];
    }

    private static IReadOnlyList<ActionData> ExploreDecompose(
        string[] parameters, WorldState state)
    {
        var maxDist = parameters.Length > 0 && int.TryParse(parameters[0], out var m) ? m : 100;
        return
        [
            ActionFactory.Create("Wander",       ("radius", (object?)30), ("maxDistanceFromSpawn", (object?)maxDist)),
            ActionFactory.Create("GetStatus"),
            ActionFactory.Create("Wander",       ("radius", (object?)30), ("maxDistanceFromSpawn", (object?)maxDist)),
            ActionFactory.Create("GetStatus"),
        ];
    }

    private static IReadOnlyList<ActionData> FindFlatAreaDecompose(
        string[] parameters, WorldState state)
    {
        var radius      = parameters.Length > 0 && int.TryParse(parameters[0], out var r) ? r : 20;
        var minFlatArea = parameters.Length > 1 && int.TryParse(parameters[1], out var a) ? a : 25;
        return
        [
            ActionFactory.Create("FindFlatArea", ("radius", (object?)radius), ("minFlatArea", (object?)minFlatArea)),
            ActionFactory.Create("GetStatus"),
        ];
    }
}
