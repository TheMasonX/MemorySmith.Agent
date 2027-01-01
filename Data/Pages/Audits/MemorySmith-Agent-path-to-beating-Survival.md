# MemorySmith.Agent: path to beating Survival

Audit handoff · `dev/round-3` at `f2c77b4` · 2026-12-31

## Instructions for the agent

Goal: a bot that starts in a fresh Survival world and kills the Ender Dragon without operator commands or human help. Review this audit, turn it into tasks, then complete them.

1. **Re-verify first.** Confirm the current head. Trace the call graph for each finding before acting. Do not rely on this document, ticket titles, comments or commit messages. Record findings that no longer reproduce, with evidence.
2. **Synthesize tasks.** Follow `AGENTS.md`: records in `Data/Tasks/*.json`, the allowed statuses and priorities, and no duplicate keys. Search existing tasks and extend them instead of duplicating. Run `pwsh ./Scripts/Test-TaskRecords.ps1`.
3. **Work in dependency order** (see Work packages). For each bug, write a failing test first.
4. **Close with evidence.** Move a task to `Done` only with file paths and test results. A unit test alone does not close an in-game behavior; it needs a live or harness run.
5. **Stop and ask** before a breaking protocol change, a new dependency (package-vetting policy applies) or anything that weakens a safety guard such as structure protection.

## Verification status

| Check | Result |
| --- | --- |
| JavaScript tests | 35/35 passed |
| C# tests | Not run: NuGet was unreachable |
| Planner output | Executed from compiled `Agent.Core`, `Agent.Construction`, `Agent.Planning` and `Agent.Tools` sources, empty Survival inventory |
| Adapter behavior | Code reading only; no Minecraft server was run |
| CI | `ci.yml` does not trigger on pushes to `dev/*` |

## Confirmed defects

| ID | Defect | Evidence | Confidence |
| --- | --- | --- | --- |
| F1 | Wooden pickaxe plan is 1 log, 4 planks, table, pickaxe. No table placement, no sticks, no planks left for the head. | Planner run; `HtnTaskLibrary.DecomposeCraftItem` and `AddCraftingTableIfNeeded`; adapter `craft` throws without a table within 8 blocks | High |
| F2 | Iron chain smelts `iron_ore`, but mining it yields `raw_iron`. | Planner run; `index.js` `smelt` matches the exact item name | High |
| F3 | Iron chain never crafts or places a furnace. | Planner run; `smelt` throws if none is found | High |
| F4 | `smelt` resolves on the first output item, takes it, closes the furnace and reports the full count. | `index.js:1697` onward | High (code), not run live |
| F5 | `GatherItem:diamond` and `GatherItem:raw_iron` emit `MineBlock` on item names that are not blocks. | Planner run; `AliasRegistry.cs`; adapter throws `Unknown block` | High |
| F6 | Any pickaxe satisfies any ore; no harvest tiers. | `ToolRequirements.cs`; `GatherGoalDecomposer.cs` | High |
| F7 | Iron and stone tool plans mine before ensuring the pickaxe tier they need. | Planner run: `stone_pickaxe` mines stone first; `iron_pickaxe` mines iron first | High |
| F8 | `diamond_pickaxe`, `furnace`, `bucket`, `shield`, `bed`, `flint_and_steel`, `blaze_powder`, `ender_eye` and `bow` plans are a bare craft with no prerequisites. | Planner run | High |
| F9 | Crafting prerequisites assume oak wood. | `AddCraftingTableIfNeeded` | High |
| F10 | No tunneling, pillaring, bridging or digging straight down. | `movements.js` (`canDig=false`, empty scaffolding list); `harvestPolicy.js:7` | High |

## Capability gaps

| Area | Present | Missing | Confidence |
| --- | --- | --- | --- |
| Food | Eat on chat command or as a shelter activity | Auto-eat, hunting, cooking, farming | Medium-high |
| Combat | Melee against listed mobs within 3 blocks, 350 ms retry | Weapon equip, attack cooldown, ranged and creeper tactics, shield, bow | High |
| Reflexes | Auto-shelter on hostiles at dusk, night or HP 8 or less; interrupt on a single hit of 6 or more | Lava, water, fall and fire handling; response to cumulative damage | Medium |
| Death | `DeathEvent` cancels the goal | Respawn point, item recovery, run resumption | High |
| Storage and sleep | None found | Chests, beds | High |
| Nether | None found | Bucket or obsidian, portal, dimension-aware navigation, fortress, blaze rods, ender pearls | High |
| End | None found | Eyes of ender, stronghold search, portal activation, crystals, dragon fight | High |
| Direction | Chat and API goals, autonomous shelter | Persistent progression goal that survives restart and death | Medium-high |

## Work packages

Split each into tasks small enough to review. Suggested priority is in brackets.

### WP0: Scored harness and CI \[Critical\]

Run alongside WP1.

- Seeded headless server, no operator commands. Record furthest milestone, elapsed time and cause of death.
- Run C# and JavaScript tests on `dev/*` pushes.
- **Accept:** one command produces a scored run, and the current head’s failure at the first pickaxe is recorded as the baseline.

### WP1: Recipe and prerequisite resolver \[Critical\]

Depends on: none. Covers F1, F6, F7, F8, F9.

- Resolve recursively from the Mineflayer registry: inventory, ingredients, station, station placement, tool tier, fuel. Replace the hardcoded tables rather than adding a fallback beside them.
- **Accept:** from an empty inventory the bot crafts a wooden and then a stone pickaxe in a non-oak biome.

### WP2: Smelting and item sources \[Critical\]

Depends on: WP1. Covers F2, F3, F4, F5.

- Map each wanted item to the blocks or mobs that yield it, including deepslate variants. Wait for the whole batch and report the real count.
- **Accept:** empty inventory to iron pickaxe, unaided, in 8 of 10 seeded runs.

### WP3: Controlled terrain modification \[High\]

Depends on: WP1. Covers F10.

- Staircase mining, pillaring, bridging, with lava, water, gravel and fall checks. Keep protection for player structures.
- **Accept:** reaches diamond depth, collects 3 diamonds and returns to the surface.

### WP4: Survival reflexes \[High\]

Depends on: none.

- Run in the adapter without waiting for the planner or LLM: eat, fight or flee, equip armor and weapon, escape lava and water.
- Evaluate `mineflayer-pvp`, `mineflayer-tool`, `mineflayer-collectblock` and `mineflayer-auto-eat` before writing replacements.
- **Accept:** survives three consecutive in-game nights in the open in at least 8 of 10 runs.

### WP5: Food, storage, sleep and death recovery \[High\]

Depends on: WP1, WP4.

- Hunting and cooking, chest deposit and withdrawal, bed respawn, item retrieval and goal resumption.
- **Accept:** after a forced death the bot recovers its items when reachable and resumes the same goal.

### WP6: Progression graph \[High\]

Depends on: WP2.

- Deterministic milestones (wood, stone, iron, diamond, Nether, stronghold, dragon) persisted across restarts. The LLM advises; preconditions decide.
- **Accept:** restart mid-run resumes at the correct milestone.

### WP7: Nether \[Medium\]

Depends on: WP3, WP4, WP5, WP6.

- Portal construction, cross-dimension state, fortress search, blaze rods, ender pearls.
- **Accept:** returns to the Overworld with enough rods and pearls for the eyes of ender.

### WP8: Stronghold and End \[Medium\]

Depends on: WP7.

- Eye triangulation, excavation, portal activation, crystal destruction, dragon combat, void safety.
- **Accept:** dragon killed in a harness run.

## Other open issues

Not survival blockers; re-verify and task separately.

- `AgentBackgroundService.cs` never references `ExecutionContext`.
- `WorldModel.Reconcile()` has no non-test caller.
- The `/agent-hub` SignalR endpoint is outside the API-key middleware (`Program.cs`).
