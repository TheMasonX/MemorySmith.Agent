# MemorySmith.Agent — Survival Autonomy, Planning, Spatial & Logistics Audit

**Branch:** `dev/round-3` at commit `f2c77b438f4a51d3033dec113d0e60f6c0ebbffb` · 2026-12-31  
**Report ID:** `a695dde6de2449cc` (synthetic)  

**Executive Summary:** MemorySmith.Agent already has a rich HTN/planner-based architecture, structured memory, and basic survival tools, but it lacks the strategic, persistent goal management, inventory logistics, and comprehensive spatial model needed to reliably “win” a Minecraft Survival game.  In practice, the agent can gather and build, but it restarts on death, wanders aimlessly, brings too much gear into danger, and never carries progress beyond a single playthrough.  To fix this, we recommend adding a *durable campaign manager* that tracks long-term milestones as a directed acyclic graph (DAG) of goals, plus a *typed spatial world model* that remembers chests, ores, hazards and portals.  Other gaps include cooking/smelting logic, automated shelter/reflex responses, and Nether/Endgame support.  Key owner decisions reinforce that the agent may use through-wall queries for parity, must stay within fair Survival rules (no creative cheats or `/give`), and should implement chest storage, safe base reserves, configurable loadouts, and death recovery (respawn at bed, compare retrieval vs rebuild).  

**Key Recommendations:** Build on the existing HTN planner by layering a **Strategic Campaign Manager** (persistent milestones, dependencies, recovery policies), a **Tactical HTN Planner** (recipes, smelting, tool tiers), a **Reactive Safety Controller** (damage, hunger, fall/fire, shelter), and a **Reliable Action Executor** (with outcome checking).  Maintain separate Knowledge vs World MemorySmith instances, keep the perception-to-planning pipeline deterministic, and make admin `/give` or teleport commands impossible in the Survival harness.  Keep “through-wall” block queries enabled by default (`AllowThroughWallBlockSearch=true`) as per owner directive, but allow disabling.  Use the scene/vision elements only as diagnostic aids; the authoritative world model comes from Mineflayer events and adapter queries.  

**Confidence:** High (~90%) in the existence of these gaps (they were confirmed by code inspection).  Moderate (~50–70%) in the precise numeric thresholds (e.g. food counts) and in the feasibility of final gates (diamond return, dragon kill).  All new work should be verified with tests and in-game runs.

## 1. Current System State & Owner Decisions

- **Strategic goals:** No persistent long-range campaign exists. Goals are flat & finite (max 5 steps); no history of completed milestones. A “restart” sets progress to zero. (Finding: confirmed by code search.)  
- **Persistence:** No durable save of world state or campaign progress; only ephemeral “SessionFacts”. Chat “remember” is just wiki editing, not state persistence.  
- **Evaluator/Learn:** Suggestions (from LLM evaluator) go to chat but not back into the planner loop.  
- **Queries & Perception:** Block queries are only used locally for building; no high-level spatial queries or environmental analysis P4–P5. `Agent.Vision` and screenshot feedback are untested (P5).  
- **Inventory/Storage:** No built-in chests or item transfer (P6). The bot can neither deposit nor withdraw from containers. No bed handling (except manually in-game).  
- **Death Recovery:** On death, the current goal simply cancels; there is no automatic respawn handling, no resume (P7).  
- **Combat & Reflexes:** Basic Melee (using `mineflayer-pvp`) is partially implemented but unproven (TK-0258 AttackInProgress). No shield or ranged tactics. Environmental reflexes (creepers, falling, lava) are incomplete.  
- **Movement & Terrain:** Basic pathfinding exists. Task TSK-0464 (movement harness) and TSK-0465 (interrupt on damage) are Done. But no structured mining style (no tunneling or bridging: F10). Staircases etc. are missing.  
- **Crafting & Smelting:** Significant bugs (F1–F10) affect tool and furnace planning: e.g. furnace never placed (F3), smelt logic (F4), wrong sources for iron/diamond (F2/F5), tier requirements (F6–F7), missing prerequisites (F8–F9). These are confirmed failures in the current HTN logic.  
- **Nether/End:** No support at all (denied by design so far).  

**Owner Policy Points:**  
1. *Through-walls allowed (default).* Keep using block queries through walls for parity with other agents. Add `AllowThroughWallBlockSearch` flag (default `true`).  
2. *Fair play only.* The bot must not use creative mode, `/give`, teleport, or operator commands in survival. Validate and lock down any hidden cheat commands in `MineflayerAdapter`.  
3. *Chest/storage support.* The bot should be able to open/use chests (especially its own or unowned), withdraw and deposit items, and track last-seen contents.  
4. *Safe reserve & logistics.* Keep a base stash that expeditions *do not* deplete for routine gathering; instead each trip gets a specified “loadout”. Before dangerous trips, ensure a rebuild kit (tools, minimal resources) is stored at base. Turn-back rules based on low food, health, durability, empty slots, or high risk. After finding rare loot, deposit it before continuing. Upon death, compare whether to retrieve versus rebuild using distance/danger. Set bed at base for respawn (and shelter over bed). Keep initial reserve heuristics (e.g. oak/stone resources) configurable via harness metrics.  

*Acceptable Play:* The bot can look up blocks through walls and query chest inventories, but otherwise must act via normal player interactions. All “external help” (memory wiki queries, LLM) must go through the official chat or planner interface, not as hidden cheats. 

## 2. Architecture & Design

Based on existing design and project roadmap, we recommend a **four-layer architecture** (preserving the HTN core):

1. **Strategic Campaign Manager:** Maintains long-term goals/milestones (wood, stone, iron, etc.) as nodes in a *Directed Acyclic Graph* (DAG) of dependencies. Decides “current campaign objective” and maps progress. Records completed milestones (via world state such as inventory, built structures, story events). Persists across runs and deaths. Implements restart logic (e.g. on death, resume or restart goal). Policies: ensure bed teleport, guard rare reserves, decide go/back.  
2. **Tactical Planner (HTN/Decomposers):** The existing HTN system that breaks goals into subgoals and actions (recipes, gathering, building). This layer will be augmented with rich preconditions (inventory, tool tiers, workstation needed), resource cost estimates, and alternative methods on failure (typed failure codes like `NoPath`, `NoTool`). Integrate GOAP if needed for state dependencies (optional).  
3. **Reactive Safety Controller:** A low-level module that interrupts ongoing tasks to handle immediate threats or needs. For example: flee hostiles, eat food when hungry, quaff potion or equip armor on danger, pick up flint or water on lava, return to lighted shelter at dusk, stop and replan on persistent failure. This is deterministic and event-driven.  
4. **Action Executor & Verifier:** Executes individual Mineflayer actions/tools (mining, placing block, crafting) and checks outcomes. Always confirms effects (e.g. “CollectedItem” events), and raises typed errors on failure. Keeps inventory state fresh and consistent with the world model.  

These layers share a **World/Belief Model**: a structured, typed map of observations (blocks, entities, chests, hazards), with time stamps and dimensions. This world model feeds the planner and safety controller and is updated by adapter events. It must be authoritative (use adapter events, not screenshot OCR) to avoid drift.

**MemorySmith Usage:** The MemorySmith wiki is for long-term knowledge (cooking recipes, strategy texts) and the World KB for dynamic state. Do not use free-text reasoning for core survival tasks; keep it rule-driven. The architecture already supports a dual-memory gateway which we should keep.

## 3. Long-Term Goals and Planning

**Findings:** Currently there is no durable “campaign state”. All goals are ad-hoc. We must encode Minecraft’s progression as a goal DAG (World 1.16+ context): e.g. get wood → make tools → get stone → make furnace → smelt iron → make iron tools/armor → gather diamonds → enter Nether (blaze rods, pearls) → stronghold (eyes, portal) → End (dragon fight). Each is a milestone with dependencies (e.g. need diamonds to get “Diamond Tools” milestone). We should define formal *milestone markers* (e.g. “have 2 diamonds and diamond pickaxe” or “portal lit”). Milestones should be persisted in a CampaignStore (e.g. JSON or MemorySmith). The planner should select the next unmet milestone as its high-level goal. If LLM input suggests a step backwards (like “build stone pickaxe” after iron), we can check past milestones and override it as done or trivial.

**Tasks:** WP9 (Goal stack & run state, Critical) covers building this. It should implement:  
- A *Milestone Graph* of dependencies (like DAG) and code to advance/detect completion (e.g. iron stage complete when iron pickaxe is in inventory or enough iron blocks collected).  
- Persist campaign progress between runs (file or MemorySmith WorldKB).  
- Resume logic on death or stop: if a run is aborted, restart the same current goal or roll back if resources were lost.  
- Integrate checkpointing: e.g. current camp location, last safe position.  
- Existing tasks: none specifically cover this, so likely new tasks needed (investigate TaskRecords).  

*Acceptance Criteria:* After restart (or fresh world), the agent consistently regains progress to the furthest achieved milestone. Example: if craft stone pickaxe milestone was done, restarting should not repeat wood gather.  

**Dependencies:** This layer underpins all goals; it depends on WP1/WP2 (to reliably craft needed items), and on WP5 (to survive long enough).  

## 4. Vision & Spatial Awareness

**Findings:** The existing system has stubs for “ScenePack” and an IVisionModel, but these are incomplete. The only location-based knowledge is temporary: e.g. a “nearest oak” query does not persist. We need a *structured spatial memory* indexed by 3D coordinates and dimension, with type annotations. Key map entries:  
- **Blocks:** Record ore deposits (last seen), tree types (wood), workstations (crafting tables, furnaces), chests/beds (own vs others), Nether portals, build shelters. Also record hazards: lava lakes, drop pits, jungle vines?  
- **Exploration:** Mark “sectors” or chunks as fully explored vs unknown to encourage directed exploration of unseen areas (avoid random wandering). Possibly represent visited nodes on a grid graph.  
- **Entities:** Rare drops (ender dragon, iron golem?), not needed for now.  
- **Through-wall search:** Owner allows through-wall block queries, so we can still use `bot.findBlock` with no-line-of-sight filter. But keep it configurable for fairness metrics.  
- **Vision/Screenshots:** The audit2 says screenshots not needed now; they can confuse things. We should not rely on computer vision for core tasks. Keep `IVisionModel` disabled or removed unless an obvious future use emerges (e.g. actual vision for dynamic mobs). For now, sensor data from Mineflayer events is enough.  

**Tasks:** WP10 (Spatial queries and memory, High) covers this. Implement:  
- An adapter query API: `FindNearestSafeBlock(resource)`, `FindClosestHazardNearby`, `IsAreaFlat(x,z,r)`, `ComputeRouteRisk(path)`, etc.  
- A place memory store: when the bot sees a furnace/chest/portal/bed/etc, it logs its coords, dimension, block type, timestamp. On leaving an area and re-entering, the agent should recall what was there (e.g. return to furnace to finish smelting).  
- Harvesting memory: remember last dug location vs random. Plan systematic mining (grid or branch mine) using known seam locations.  
- Path management: store safe trails vs dangerous ones (e.g. if failing path finding in lava, mark area hazardous).  
- Integration: query functions used in goal preconditions (if “make charcoal” goal, query nearest furnace; if no safe ore within N blocks, trigger clearing rubble).  
- Evidence: TSK-0462 (bounded exploration) is Done, but we need durable knowledge, so possibly TSK-0462 must be revalidated or extended.  

*Acceptance:* Agent returns to known furnace or chest after respawn and finds it (even if not in line-of-sight initially). It does not re-mine ore veins it already depleted earlier (by recording them).  

## 5. Crafting, Smelting and Tools

**Findings:** Numerous defects in the current crafting/smelting logic (F1–F9). We must fix the recipe resolver and smelting logic:  
- **Recipe Resolver (WP1, Critical):** Ensure crafting prerequisites (crafting table, sticks) are auto-inserted. Use Mineflayer’s recipe registry to compute needed ingredients recursively (e.g. wood plank→stick). Remove hard-coded “only oak” assumptions (F9). Enforce tool tiers: don’t allow stone pickaxe to count for iron ore (F6) and ensure that if the recipe needs an “iron_pickaxe”, an iron tool is planned, not wood/stone (F7). Accept test: from empty inventory, the bot should craft wood pickaxe then stone pickaxe in a non-oak biome (with birch, spruce, etc.).  
- **Smelting and Sources (WP2, Critical):** Map each crafted target to needed raw resource. Fix raw_iron vs iron_ingot mapping (F2). Auto-craft and place a furnace if needed (F3). Wait for furnace to smelt all items before collecting (fix F4). Recognize diamond drops (F5). Accept test: 8/10 seeded runs should reach iron pickaxe without human help.  

*Acceptance:* Tests from WP1/2: e.g. wooden+stone pickaxe crafting, iron pickaxe from ore runs. Track success via headless harness.  

## 6. Movement & Survival Reflexes

**Findings:** Basic pathfinding is in place (WP3 builds on TSK-0464,0465 which are done). But digging, bridging, lava/cave handling are missing (F10). Reflex modules (WP4) are incomplete: currently the bot must wait for planner to give an “Eat” goal. We need an *autonomous reflex loop* (or event handlers) that immediately eats when hunger < threshold, flees or shields when attacked, dodges creepers/blazes, stops falling, and builds quick safety bridges over gaps or lava. Use `mineflayer-tool` and `mineflayer-auto-eat` or custom code. Also employ Minecraft survival mechanics (regeneration at >4 hearts, sprinting, etc.). Consider the existing Mineflayer “pvp” and “auto-eat” plugins.  

**Tasks:**  
- WP3 (Terrain modification, High): Implement stepping down/up, stair-building, bridging gaps (especially ravines or water), lava/fire avoidance (e.g. placing blocks to divert lava). Extension of navigation. Accept: run to diamond depth, collect 3 diamonds, return in 8/10 runs.  
- WP4 (Reflexes, High): Implement immediate reactions:  
  - **Eating:** When food drops below threshold or on sustained HP loss, pause plan and eat from inventory (cooked meat prioritized).  
  - **Combat:** Equip best gear (TSK-0311), use sword/axe vs melee mobs, shield against arrows and creepers, bow if developed later. If mob hp > certain, kite or take cover.  
  - **Hostile Shelter:** If multiple phantoms/spiders at night, cut down a tree or drop to safe ground and sleep (if bed exists).  
  - **Escape:** On low HP (<3 hearts) or on catching fire, abort gathering and retreat.  
  - Use `mineflayer-auto-eat`, `mineflayer-pvp` modules or equivalents.  
Accept: Survive at least 3 consecutive nights (on an open plain) in 8/10 runs without starving or dying.  

*Evidence:* TSK-0258 (AttackEntity) is in progress, TSK-0492 (SurviveNight acceptance) is InProgress.  

## 7. Inventory, Storage & Death Recovery

**Findings:** The agent has no container logic (P6). We must implement a **Container Manager** and **Logistics Policy**:  
- **Chest & Deposit:** The agent should build and use chests at its base. Implement actions: Craft chest, place it at base, deposit surplus items. On loadout, withdraw needed items from base chest. Handle partial deposits (if inventory full) gracefully. The planner should treat stored items as available stock to avoid recollecting (e.g. “needs 8 coal, but 3 in chest → gather 5 only”).  
- **Loadouts & Reserves (WP12, High):** Define a config for base reserves (e.g. 16 logs, 8 coal, spare tools) that are not drawn until after death. On starting an expedition, only take needed items (pick up rest on return). Ensure a minimum rebuild kit (tools + wood/food) remains behind for worst-case.  
- **Turn-back rules:** If below threshold (food< X, durability<Y, armor broken), or threat too high, abort mission and return to base to restock.  
- **Depositing Rare Finds:** On finding diamonds, emeralds, netherite, deposit them immediately before continuing other tasks.  
- **Bed/Respawn:** Support setting a bed respawn near base. On death, auto-respawn at bed and re-equip from storage (ambiguous, but at least resume from same base with stored kit). Compare death-recovery: if items are still in loaded chunks (<5 min despawn), attempt retrieval; else rebuild from stored resources. Incorporate Nether-specific despawn timers if in Nether (where item despawn ≈ a minute).  

**Tasks:**  
- WP11 (Containers & storage, High): Code for `bot.on('blockCollect'/'blockPlace')` for chests; add Planner tasks for deposit/withdraw. Maintain a map of chest contents (last seen); always query chest on open. Accept: After a death, bot deposits items before dying, respawns, withdraws correct loadout, and does not re-gather stockpiled resources.  
- WP12 (Reserves & recovery, High): Implement base stock, loadout logic, turn-back triggers. After a forced death in an island or distant location, the bot should recover useful items (if possible) or fall back to rebuild from base and resume quest (e.g. “mine an iron ore” is next, rather than restarting from wood). Measure lost value per death.  

*Acceptance:* In test harness, if the agent dies with items in a chest, the next run should start with those items restored and proceed to the same milestone (do not drop to wooden tools again).  

## 8. Nether, Endgame & Scoring (Medium)

**Findings:** Not attempted. We add these only after core systems are stable.  

- **Nether (WP7):** Tools/goals: bucket, obsidian, blaze rods (via fortress), ender pearls (via pigmen/trading). Implement portal-building (10 flint/steel, 10 obsidian), Nether navigation (3D pathfinding, vertical hunts). Tally rods/pearls.  
  *Accept:* Agent returns to Overworld with ≥ 12 blaze rods and 4 ender pearls in test runs.  
- **Stronghold/End (WP8):** Goals: craft eyes of ender, triangulate/locate portal, clear obsidian to activate, kill crystals (using archery or bridging to hit with snowballs if available), then dragon combat.  
  *Accept:* Agent kills dragon in a harness run.  

These depend on WP0-6 to be solid. They involve high risk (luck) and long runtime, so may be experimental.  

## 9. Testing and Acceptance Criteria

We will use a **headless harness** (existing LAN testbed, 1.16.5 Java) to measure success on milestones. No operator overrides. Goals should be achieved *without cheats*. Testing approach:  
- **CI:** Ensure Node/C# tests run on dev branch. Fix CI trigger (it currently skips dev/*). Merge MineflayerAdapter tests (TSK-0444).  
- **Harness metrics:** For each run, record highest milestone reached, time, cause of death. Use seeded runs (e.g. fixed seed worlds or multiple trials).  
- **Gate targets:** (from prior audits) e.g.:    
  - Wooden pickaxe & stone pickaxe crafting in first minute (milestones: tools).  
  - Iron pickaxe (iron ore -> smelt + craft) in ≥8/10 runs.  
  - Survive >3 nights in 8/10 runs.  
  - Collect 3 diamonds and return (WP3 goal) reliably.  
  - Death/recovery: after death, restart should resume at same milestone in ≥8/10 runs.  
  - Nether rods/pearls (WP7) in some runs.  
  - Dragon kill (WP8) as stretch goal.  

These are **targets**, not guaranteed success. We must quantify confidence (likely low for final milestones) and iterate.  

## 10. Work Packages & Task Plan

We consolidate and de-duplicate the previous audits’ WP lists into a dependency-ordered implementation plan:

1. **WP0: CI & Survival Harness (Critical).** Improve test harness: one command to launch survival run and log score. Run C#+JS tests on every push. Baseline: first pickaxe failure recorded. (Existing tasks: ensure adapter tests TSK-0444 is addressed.)  
2. **WP1: Recipe & Prerequisites (Critical).** Fix crafting dependencies (F1,6–9). No prereq is assumed done; recursive resolve in planner. *Accept:* Wooden and stone pickaxes crafted from fresh start (non-oak biomes). (Tasks: possibly update or reopen related HTN tests.)  
3. **WP2: Smelting & Sources (Critical).** Fix furnace and smelt chain (F2–F5). Map items to raw sources (blocks vs mobs). *Accept:* Reach iron pickaxe unaided in ≥8/10 runs.  
4. **WP3: Terrain Movement (High).** Implement staircase, pillar, bridging, avoid falls/gravel/lava. *Accept:* Mine to diamond level, get 3 diamonds, return to surface.  
5. **WP4: Survival Reflexes (High).** Implement eat-on-hunger, combat equips, hostile avoidance, auto-shelter at dusk/night, fire/fall escape. (Check/refactor existing `mineflayer-pvp`, `-auto-eat`.) *Accept:* Survive 3 nights in 8/10 runs.  
6. **WP5: Inventory, Storage, Death Recovery (High).** Add chest deposit/withdraw, loadout logic, turn-back rules, bed respawn. Base reserves as config. *Accept:* After forced death, items are recovered if reachable and the same long-term goal is resumed (no regression).  
7. **WP6: Progression Graph (High).** Encode deterministic milestones (wood→stone→iron→diamond→Nether→End) with persistence. The LLM can still issue goals but the campaign manager will filter/track them. *Accept:* System recognizes and restores state: e.g. if oak logs goal was done, it immediately moves to stone tools goal after restart.  
8. **WP9: Goal Stack & Run State (Critical).** (Overlaps WP6) Implement goal suspension/resumption; interrupt criteria. Store goal stack, attempts, and reasons. Typed failure handling. (No explicit existing tasks for this.) *Accept:* Active goal can be paused for safety, then resumed later.  
9. **WP10: Spatial Queries & Memory (High).** Build spatial memory of resources, hazards, chests, portals, unexplored areas. Provide planner queries (nearest ore, safe spot). *Accept:* Agent returns to remembered furnace after respawn.  
10. **WP11: Containers & Storage (High).** Add chest actions to adapter (inspect/deposit/withdraw). Track contents. Only use “owned” chests by default. *Accept:* On restart, withdraws needed items without regathering banked ones.  
11. **WP12: Reserve, Loadout & Recovery (High).** Base stash (log, food, tools). Assign each mission a loadout. Deposit rare finds. Compare death-recovery vs rebuild on each death. *Accept:* Rare items (diamonds, netherite) are always banked before further use; agent seldom carries full inventory to fights.  
12. **WP7: Nether (Medium).** Only after routine success. Portal creation, fortress and blaze rod/pearl collection.  
13. **WP8: End/Dragon (Medium).** Eyes of ender, stronghold, portal, crystals, dragon.  

**Notes:** Where dependencies overlap (e.g. WP9 depends on WP1 and WP2 being reliable), tasks should be scheduled accordingly.  

## 11. Task Inventory Mapping

We identify existing tasks (Data/Tasks) related to above work, to avoid duplication:

| Task Key | Status  | Description (from Data/Tasks)                      | Relevance / Next Step |
|---------:|:--------|:---------------------------------------------------|:---------------------|
| TSK-0258 | Backlog/InProgress | `AttackEntity` (enhance combat against mobs) | Covers WP4 (reflex combat). Still open. |
| TSK-0311 | InProgress | `EquipOptimalCombatGear` (auto-equip weapons/armor) | WP4 (reflex combat). Monitor completion. |
| TSK-0444 | Backlog | `Wire Mineflayer adapter tests into CI` | Part of WP0 (CI). Enable tests in CI. |
| TSK-0462 | Done     | `bounded exploration/spatial reports`       | Spatial awareness base. Revalidate for WP10. |
| TSK-0464 | Done     | `movement harness`                         | Basic navigation. Keep for WP3 foundation. |
| TSK-0465 | Done     | `interrupt navigation on stop/damage`      | Good interrupt. Extend for WP9 recovery. |
| TSK-0467 | Done     | `checkpoint verification (live blueprint)` | Observations logging. Reuse pattern for milestone checks. |
| TSK-0473 | Backlog | `WebSocket reconnect/clean close`          | WP0: fix clean disconnect (not survival-critical, but should not freeze CI). |
| TSK-0474 | Backlog | `adapter startup/shutdown audit`           | Ensure safe start/stop (WP0). Re-validate. |
| TSK-0475 | Backlog | `bridge event parsing robustness`          | Protect adapter (WP0). |
| TSK-0478 | Backlog | `LLM evaluator contract`                  | Planned LLM integration (can defer). |
| TSK-0479 | Backlog | `planner overflow/silent drops`           | Ensure no silent plan failures (WP0/1). |
| TSK-0481 | Backlog | `planner cancellation/replan`             | Confirm cancel logic (WP9). |
| TSK-0487 | Backlog | `general bug/risk audit`                  | Ongoing code review. |
| TSK-0488 | Backlog | `security/config audit`                   | Check cheats (disallow `/op`/`/give` on LAN). |
| TSK-0489 | Backlog | `tool layer/sweep audit`                  | Validate all tools (mining, crafting) for silent failures (WP1/2). |
| TSK-0491 | Backlog | `truthful connection/readiness status`    | Important: ensure bot’s “ready” event is tied to spawn. Impacts WP0. |
| TSK-0492 | InProgress | `SurviveNight live acceptance`          | Task for WP4: verify nightly survival. Continue. |
| TSK-0493 | Backlog | `post-shelter planning`                  | WP4/6: after first shelter, start goal. |

*New tasks may be needed* for: campaign manager, milestone tracking, chest UI, death recovery logic. If none exist, create them (e.g. TSK-05XX) with references to these findings. Always link to code and harness evidence when done.

## 12. Acceptance Testing Strategy

- **Unit/Component Tests:** Add C# tests for recipe resolver, inventory logic, goal-dag behavior. E.g. test that crafting with no crafting table in inventory triggers a `PlaceBlock` action to create one. Use the in-repo test suites (currently 35/35 JS tests passed).  
- **Integration/Harness Tests:** For each WP above, write automated runs: e.g. spawn world, let agent run for X minutes or until milestone, collect logs. Fail Ci if it dies at certain stage (regression).  
- **Metrics:** Track success rates (e.g. % runs completing stone milestone, iron milestone, survival length). Use these to tune thresholds (food counts, reserves).  
- **Live Trials:** Eventually run on a real game to catch issues CI can't (pathfinding in dense caves, multiple creatures, etc.).  
- **Record Evidence:** For every Done task, attach world/inventory logs or screenshots demonstrating the outcome. 

## 13. Open Questions & Risks

- **Minecraft Version Differences:** The target is 1.16.5 (reference). Any version-specific block/item behavior (e.g. portal logic) must be accounted for in code, not assumed.  
- **Randomness:** Harvest yields and mob spawns are random. We will need either multiple runs to average, or long timeouts.  
- **Performance:** The World model and planner must remain performant even with many discovered points of interest. We assume reasonable bounding (cache only recent or high-priority POIs).  
- **Evaluation of GTDs:** There are no absolutes (e.g. how much diamond is “enough”). We will start with informal heuristics and adjust.  
- **Vision Model:** We choose to delay or remove it if unused. If later computer vision is desired, isolate it so core logic doesn’t break.  

## 14. Agent Handoff Instructions

- **Re-verify Current State:** Before doing anything, ensure the `dev/round-3` branch is up-to-date. Check commit history, tests, and world behavior.  
- **Task Management:** Use `Data/Tasks` and `AGENTS.md` to record new findings. Update existing tasks where relevant (e.g. add evidence to TSK-0492 after implementing night survival). Do *not* duplicate tasks. Ensure keys and priorities follow project conventions.  
- **Fail-Fast & Evidence:** For each defect/feature, write a failing test first. On making code changes, re-run harness to confirm the desired behavior. Add new tests where missing.  
- **No Breaking Changes:** Do not alter the core architecture or remove deterministic behaviors without council. All LLM or GOAP additions should be backward-compatible or behind flags.  
- **Branching & CI:** Develop on feature branches. Enable CI on `dev/*` and ensure all tests pass (the PR template and AGENTS guidelines must be followed).  
- **Progressive Delivery:** Aim for the listed acceptance criteria but commit to each smaller goal. E.g. “WP1 tasks done: can craft stone pickaxe” should be its own milestone. Tag evidence in code or harness logs in PRs.  
- **Milestone Tracking:** Use the campaign store (file or MemorySmith) and add telemetry that can be queried (`GET /api/agent/status`) to confirm highest milestone reached in a run.  
- **Documentation:** Update `Data/Pages/vision.md` or `architecture.md` with any new components (e.g. storage system, campaign manager) as needed. Include assumptions (e.g. food value per cooked meat).  

**Risks:** Overfitting to tests (e.g. static seed worlds) is possible, so vary worlds. The agent must also remain mindful of dynamic hazards, not just repeat what it saw. Balance reactive interrupts so it doesn’t get stuck oscillating (tweak cooldowns).  

**Conclusion:** This audit synthesizes prior findings and priorities into a unified plan for making MemorySmith.Agent a robust Survival player. The tasks above form a dependency graph: fix recipes (WP1) before progression (WP6), add reflexes (WP4) and storage (WP11) to enable longer runs, then tackle Nether/End. Each step has clear acceptance criteria drawn from earlier audits.  With systematic implementation and rigorous testing, the agent should progressively achieve reliable milestones and ultimately the Ender Dragon, fulfilling the owner’s goal of a self-sufficient Minecraft bot.  

