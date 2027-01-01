# MemorySmith.Agent audit 2: planning, spatial awareness, storage and risk

`dev/round-3` at `f2c77b4` · 2026-12-31

Companion to [MemorySmith.Agent: path to beating Survival](https://claude.ai/artifact/85PvmAMSCtJn9a9g9mfP46) (audit 1: F1–F10, WP0–WP8). Its agent instructions apply here too: re-verify before acting, record tasks per `AGENTS.md`, write failing tests first, close with evidence.

## Owner decisions

1. Finding blocks through walls is **acceptable**, to even the playing field. Make it configurable eventually; not urgent.
2. The agent should otherwise stay **within reasonable gameplay bounds**.
3. The agent should be able to **query chests, take items and store items**.
4. It should **keep a safe reserve** and not carry everything into danger.

Decision 4 comes from the owner watching AI players in a recent Minecraft episode: they tended to carry everything, die, restart, and stock up too little.

**Proposed reading of "reasonable bounds" (confirm before enforcing):** Survival only; no operator commands, creative supply or teleporting. The planner has creative-mode `/give` paths, so the harness must assert Survival and fail a run that issues commands.

## Current state

| ID | Finding | Evidence | Confidence |
|---|---|---|---|
| P1 | Goal sequences are flat, capped at 5 steps and only advance forward | `TaskSequenceGoal.cs` | High |
| P2 | No goal or run-state persistence found. Chat "remember X is Y" facts do persist. | `SessionFacts.cs`; code search | Medium-high |
| P3 | Evaluator suggestions are logged or sent to chat, not passed to the planner | `AgentBackgroundService.cs` ~2406, ~3494 | High |
| P4 | Block query results serve only build checks and chat answers; entity query results are only counted in a log. Neither enters world state. | `AgentBackgroundService.cs:956-995`; `WorldStateProjector.cs:431` | High |
| P5 | `Agent.Vision` has no production references | Reference search | High |
| P6 | No container, item transfer or bed support found | Search of adapter and C# sources | High |
| P7 | Death cancels the goal; no recovery or rebuild | `case DeathEvent` in `AgentBackgroundService.cs` | High |

Findings are from code reading. No live server run.

## Work packages

### WP9: Goal stack and run state [Critical]

Depends on: none. Do alongside WP1; underpins WP6. Covers P1–P3.

- Layers: progression graph (milestones) → task planner (methods with preconditions, cost, risk) → adapter reflexes. The LLM picks among valid options and diagnoses new failures through typed output.
- Urgent needs suspend the active goal and resume it afterwards.
- Derive milestone completion from inventory and world state, so losses move progress backwards.
- Persist the goal stack, attempts, failure reasons and known places.
- Typed failures (`NoPath`, `MissingTool`, `Died`) select a different method.
- **Accept:** a food interrupt and a process restart both resume the same milestone; a repeated failure changes method.

### WP10: Spatial queries and place memory [High]

Depends on: WP9 for storage. Covers P4, P5.

- Adapter queries that return conclusions: nearest safe resource, hazards next to a dig, flat site, route risk.
- Remember table, furnace, chests, bed, portals, death site, ore and explored sectors, each with dimension and last-seen time.
- Explore unvisited sectors instead of wandering randomly.
- Through-wall search stays on. Later, add a setting such as `AllowThroughWallBlockSearch` (default `true`) and record it in harness results.
- Screenshot vision is not needed now. Remove `IVisionModel` unless a task requires it.
- **Accept:** after leaving the area and restarting, the bot returns to a remembered furnace and re-checks that it still exists.

### WP11: Containers and storage [High]

Depends on: WP1, WP10. Covers P6.

- Actions: inspect, deposit, withdraw; craft and place chests.
- Record contents as last seen. Re-read on open, since others can change them.
- Report actual transferred counts. Handle full inventory, full chest, blocked lid and missing chest.
- By default, use only chests the bot placed or was given permission to use.
- The planner counts stored items before gathering more.
- **Accept:** deposits surplus, restarts, withdraws the right items and does not re-gather stocked materials.

### WP12: Reserve, loadout and recovery [High]

Depends on: WP5, WP9, WP11. Covers P7.

- Keep a **base reserve** that expeditions cannot draw on, except to rebuild after a death.
- Give each expedition a **loadout**: carry what the task needs, bank the rest, especially spare diamonds and other rare items.
- Before high-risk travel, require a stocked **rebuild kit** at base or a nearby cache.
- Define **turn-back rules**: low food, health, tool durability or free slots, or rising danger.
- Deposit rare finds at the first safe opportunity.
- After death, compare recovery with rebuilding. Consider distance, danger, dimension and the dropped-item despawn timer (normally 5 minutes while loaded).
- Set a bed respawn point near the base.

Starting values, all configurable (proposals to tune in the harness, not tested):

| Reserve item | Starting minimum |
|---|---|
| Cooked food | 16 |
| Spare pickaxe and weapon | 1 each, stone or better |
| Iron ingots (after iron stage) | 8 |
| Logs | 16 |
| Fuel | 8 coal |

- **Accept:** after a forced death with items unrecoverable, the bot re-equips from storage and resumes without starting from wood.
- **Measure:** value lost per death, time to re-equip and deaths per milestone.

## Updated order

1. WP0 (harness) with WP1 (resolver) and WP9 (goal stack).
2. WP2 (smelting), WP4 (reflexes).
3. WP3 (digging), WP6 (progression graph).
4. WP10 (place memory), then WP11 (storage).
5. WP5 with WP12 (food, death recovery, reserve).
6. WP7 (Nether), WP8 (End), once recovery passes repeatedly.
