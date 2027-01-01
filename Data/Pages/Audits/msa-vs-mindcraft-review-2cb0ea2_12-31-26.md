# MemorySmith.Agent vs. Mindcraft: updated review

**Reviewed:** `dev/round-3` at `2cb0ea2` (December 31, 2026) against [Mindcraft v0.2.0](https://github.com/mindcraft-bots/mindcraft/releases/tag/v0.2.0).
**Method:** static read of the code. I did not build it, run it, or read every changed file.

## Summary

Today's push closed several gaps from my last pass. You now have a wiki lookup, a persisted activity log, a dashboard activity view, MCP diagnostics, follow and patrol, melee defense, and night shelter.

The next step is to **connect these pieces**:

1. **Trace it.** Give every request one ID from chat to world result.
2. **React.** Grow the reflex layer: eating, hazards, combat, unstuck.
3. **Close the loop.** Feed tool results back to the model, under strict limits.
4. **Keep it deterministic.** Code decides and verifies. The model interprets and proposes.
5. **Measure it.** Run the same scenarios and compare success rates.

## What changed since the last report

| Area | Now | Still open |
| --- | --- | --- |
| Wiki | `MinecraftWikiClient` with disk cache and search; chat `lookup` intent; `SearchWiki` tool | No game-version check; only chat clearly uses the answer |
| Insight | `ActivityLog` (memory plus JSONL, 14 days), LLM recording for chat, planner, and evaluator, `/api/activity`, dashboard view | No shared trace ID or token counts |
| Agent access | MCP tools for status, capabilities, activity, logs, stop, shutdown | No replay or step-through |
| Survival | Melee defense, retreat, soil refuge, shelter exits, follow, patrol | Eating, sleep, armor, hazard escape |
| Memory | Saved facts are held apart from the rolling chat buffer; `remember` handled | Relevance and compaction |
| World model | Entity observations reach the projector and prompts | Richer terrain and container state |
| Adapter | Real `vec3` package; lint runs in CI | Adapter tests do not run in CI |

## Debugging and insight

You have the raw events. What is missing is the **causal chain**.

### 1. One trace ID

```text
chat -> LLM call -> intent -> goal -> plan -> action -> adapter event -> verified result
```

Put `traceId`, `parentId`, and `goalId` on `ActivityEntry`, and pass `traceId` to the adapter with each command. The dashboard can then show one request as a tree.

### 2. Decision records

Record why, not only what:

| Decision | Record |
| --- | --- |
| Interpreter choice | Regex or LLM, and why |
| Goal created | Intent, parameters, confidence |
| Plan selected | HTN method chosen, methods rejected, failed preconditions |
| Replan | Trigger, expected state, observed state |
| Reflex | What fired, what it interrupted, whether work resumed |

For HTN, "rejected because no crafting table is nearby" is exact. You do not need to ask the model to explain itself.

### 3. Tools for you

- **`why` and `what are you doing` in chat:** answer from the trace, with no model call.
- **`[BUG]` snapshot:** when a message starts with `[BUG]`, save the last 60 seconds of activity, world state, inventory, queue, config, and commit hash into one folder.
- **State inspector:** goal stack, queue, current action, timeouts, active reflex.
- **Cost panel:** calls, tokens, latency, and parse failures per purpose.
- **World overlay:** target block, path, and nearby threats. [`prismarine-viewer`](https://github.com/PrismarineJS/prismarine-viewer) is a candidate; check version support first.

### 4. Replay

- **Event replay:** feed recorded adapter events to the projector and planner. This reproduces logic bugs without Minecraft.
- **Prompt replay:** rerun recorded prompts on another model or prompt and compare the parsed intents.

Both fit your deterministic design. They also turn a `[BUG]` snapshot into a regression test.

## Wiki and knowledge tools

The lookup is a good start: main articles only, size limits, cache, a custom user agent, no redirects, and the text marked as untrusted.

Use **two sources with different jobs**:

| Question | Source | Why |
| --- | --- | --- |
| Recipes, drops, harvest tool, block and food data | [`minecraft-data`](https://github.com/PrismarineJS/minecraft-data) | Exact, offline, matched to a game version |
| Mob behavior, spawning, mechanics, strategy | Minecraft Wiki | Prose that data tables lack |
| Your base, chests, preferences, past failures | MemorySmith | Your world only |

Recommended additions:

1. `LookupRecipe`, `LookupBlock`, `LookupItem`, and `LookupEntity` over `minecraft-data`. The planner should use these directly, with no model call.
2. `SearchWiki` with a `section` argument, so long pages do not lose the useful part.
3. Return the page title, revision, and URL with each excerpt. Show them in the trace.
4. Tell the model the server version. Wiki pages can describe a different one.
5. Keep cached wiki text separate from your own memory. The wiki uses [CC BY-NC-SA](https://minecraft.wiki/w/Minecraft_Wiki:Generative_AI_policy), which matters if you release it.

## Survival reflexes

Run these in the adapter with no model call. Report each one to .NET.

| Priority | Reflex | Notes |
| --- | --- | --- |
| 1 | Escape lava, fire, and drowning | Preempts everything |
| 2 | Retreat or defend | Extend today's logic to ranged and explosive mobs |
| 3 | Eat | Choose safe food at a set hunger level |
| 4 | Unstuck | Stop, step back, repath, then report failure |
| 5 | Equip armor and weapon | On pickup and before combat |
| 6 | Sleep or shelter | Bed first, soil refuge as fallback |

Add **one arbiter** that owns movement. Each reflex gets a priority, a timeout, and a resume rule. Without it, follow, patrol, defense, and tasks will fight over the pathfinder.

## Deterministic AI and the feedback loop

```text
observe -> choose (HTN first) -> act -> verify in world -> done | retry | replan | ask player
                    ^ model proposes only when HTN has no answer
```

- **One action contract:** parameters, preconditions, expected effects, timeout, interrupt rule, typed failures.
- **Verified completion:** inventory or block state decides, never the model's reply.
- **Failure codes:** `no_path`, `missing_tool`, `missing_material`, `interrupted`. Each maps to a fixed recovery where possible.
- **Limits:** maximum steps, model calls, and repeated failures per goal.
- **Learned skills:** save a verified action sequence as data. Do not run model-written code yet.

## Other harness features

| Feature | Value |
| --- | --- |
| `GoTo` player, block, landmark | Basic companion ability |
| Containers: inspect, deposit, withdraw | Unlocks base chores |
| Give and discard items | Visible cooperation |
| Named places (`base`, `mine`) | Cheap and very useful with MemorySmith |
| Ask the player, then resume | Better than guessing |
| Task list with pause and resume | Survives reflex interrupts and death |
| Timers and event waits | Furnaces, crops, dawn |
| Death recovery | Save position and goal, offer to return |
| Per-tool enable switches | Easier experiments |
| Scripted mock model | Tests without tokens |
| Scenario suite | Gather, craft, smelt, build, night, death, reconnect |

## Roadmap

| Phase | Work | Done when |
| --- | --- | --- |
| 1. See | Trace ID, decision records, `[BUG]` snapshot, adapter tests in CI | You can explain any failed request from one view |
| 2. Measure | Mock model, event replay, five seeded scenarios | One command reports success rate and time |
| 3. Survive | Arbiter, hazard escape, eat, unstuck, equip | Night and hazard scenarios pass repeatedly |
| 4. Know | `minecraft-data` tools, better wiki sections and citations | Recipes need no model or wiki call |
| 5. Act | Action contract, containers, GoTo, bounded loop, ask and resume | A multi-step chore completes and is verified |
| 6. Grow | Saved skills, goal mode, vision, more bots | Each addition improves a scenario score |

**Suggested next sprint:** trace ID, request tree in the dashboard, `[BUG]` snapshot, `npm test` for the adapter in CI, and `LookupRecipe`.

## Later, before any public release

These are not current priorities.

- Default `AllowDestructiveCommands` to `false` and add trusted players. It is still `true`.
- Require an API key. The committed `ApiKey` is null, and MCP can stop or shut down the agent.
- Run CI on `dev/**` pushes. Today it covers `main`, `master`, `feature/**`, and PRs to the first two.
- Review wiki attribution and cached content.
- Remove the old `AgentRuntime` registration (TSK-0369) when you next touch that wiring. This one is cleanup, so sooner is fine.
- Merge `dev/round-3` into `main`.

## Open questions

1. Which hurts most now: wrong understanding, bad planning, or failed movement and actions? The traces should answer this.
2. Do you prefer to debug in the dashboard, or through a coding agent over MCP? That sets where to build first.
