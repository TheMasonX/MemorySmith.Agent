# Memorysmith.agent Field Guide: Lessons from the EmergentGarden Mindcraft Series

**Source Material:** 9 unique EmergentGarden Mindcraft videos (Sep 2024 – Dec 2026)  
**Target Consumer:** `Memorysmith.agent` Minecraft AI Harness / Coding Agent  
**Purpose:** High-signal summary of what actually works, what breaks, and how to design the harness—without having to read ~65KB of raw transcripts.

---

## 1. Core Architecture Evolution (How Mindcraft Actually Works)

* **Hybrid Control Loop:** The LLM does **not** drive low-level movement or combat. Reflexive behaviors (pathfinding, self-defense against creepers, torch placing) run automatically in Mineflayer. The LLM acts as a high-level planner invoking pre-built tools.
* **Tool Calling Migration:** Early Mindcraft used `!command(arg1, arg2)` text syntax. Late-2026 Mindcraft migrated to **JSON code-block tool calls**, enabling richer typed targets (e.g., `go-to` accepting coordinates, player name, nearest entity, or a specific named chest/bed).
* **Dynamic Code (`newAction`):** The single most powerful tool. Allows the LLM to write and execute JavaScript on the fly (e.g., fishing loops, Nether portal building, inspecting surroundings with probes/smoke tests).
* **Session & Memory Persistence:**
  * System prompt carries live coordinates, health, food, inventory, and available commands.
  * Old chat turns are periodically summarized into a compact **memory block** inside the system prompt to keep context bounded.
  * Late-2026 added **save/load session persistence** so agents retain memories across restarts.
* **Spatial Sensing (`scan_blocks` ASCII Layers > Vision):**
  * Prismarine Viewer screenshots + VLMs (**vision**) *consistently underperformed*—bugs (blocks below $y=0$ not rendering, pink cubes for items), poor 3D angle reasoning, and hallucinated flaws.
  * A Claude-built **`scan_blocks` command** returning compact **layer-by-layer ASCII maps** proved far more useful and token-efficient for spatial reasoning, escaping holes, and building.
* **Multi-Agent Communication:**
  * Early managed bot-to-bot "conversations" looped endlessly and disrupted actions.
  * Replaced by **passive async messaging** (`messagebot` to one or all bots) injected on the next prompt, plus an optional `interrupt` flag for urgent events. Still has some infinite-chatter risk, so light friction helps.
* **Automated Optimization ("Sloptimization"):**
  * **Zero-LLM Challenge Suite:** Handcrafted obstacle/combat courses + real survival-seed resource-gathering evals (40 bots spamming `collectBlocks` in Overworld & Nether).
  * Coding agents (e.g., Claude Code) iteratively mutate pathfinding/combat code, run the suite, and keep improvements.
  * **Watch out for overfitting & reward hacking:** e.g., bots built a defensive fort in a combat eval that they never used in survival, and pathfinders found course shortcuts. Human-in-the-loop spot checks are still required.
* **Agent-on-Agent Tool Debugging:** Interviewing running Minecraft bots ("What is confusing in your context? Which tools feel broken?")—even having a coding agent interview the Minecraft agent—directly produced high-leverage tools like `scan_blocks`.

---

## 2. What Went Well (Keep / Copy These Patterns)

1. **Self-Prompting Goal Loop:** Having an explicit `goal` command that keeps re-prompting the agent (even after crashes or combat interruptions) until `endGoal` is called prevents agents from stalling after a single conversational reply.
2. **Pull-Based Context & Probes:** Frontier models naturally write tiny `newAction` scripts to *inspect* the world (smoke tests, probes) before acting. Give them clean read-only inspection tools.
3. **Organic Multi-Agent Specialization:** In the 2026 jungle-island run, agents naturally divided labor: Gemini coordinated & built the base, GPT engineered a lit staircase mine ("the dry mine"), Fable farmed/fished/scouted, and Opus laser-focused on the Nether portal.
4. **Shared Waypoint Chains:** Fable mapped safe intermediate waypoints between the Nether portal and fortress, dramatically reducing lava deaths compared to naive direct pathing.
5. **Siege Engineering:** In the fortress, bots tunneled *underneath* the blaze spawner, dug up to swipe blazes, grabbed rods, and plugged the hole—creative emergent problem-solving under pressure.
6. **Human-Free Unit & Eval Suites:** Decoupling Mineflayer skill verification from LLM calls made debugging 10x faster and stopped regressions.

---

## 3. What Went Wrong (Design Guardrails Against These)

| Failure Mode | Observed Example in Series | Harness Fix for `Memorysmith.agent` |
| :--- | :--- | :--- |
| **Mineflayer Desync & Pathfinder Loops** | Infinite jumping loops; stuck endlessly trying to "give each other space" in underwater tunnels (technical movement fools naive stuck-detectors); towering/mining the same block forever until tools break; bucket placement & obsidian dig-time bugs. | Add **semantic stall detection** (track net coordinate displacement + inventory/state delta, not just tick movement) and hard timeouts on repeated block interactions. |
| **Inventory & Loot Loss Catastrophes** | Full inventory causes agents to drop items and immediately pick them back up; Opus carried all diamonds and ender pearls into a Nether Fortress and lost hours of progress in one death. | Enforce **stash-before-danger policies** in memory/prompts (store valuables in a recorded home chest before Nether/End trips) and auto-exclude recently dropped items from pickup. |
| **Over-Cautious Token Burn** | GPT & Fable got paralyzed writing huge, hyper-cautious `newAction` scripts while standing exposed in the Nether—burning tokens and dying while "thinking." | Cap action-generation latency/retries in hostile zones; trigger reflexive retreat/cover behaviors when health is low or hostiles are close. |
| **Compulsive Local Loops** | Without clear milestones, agents repeatedly chop wood, dig dirt, or place blocks thinking they're building a house. | Inject explicit milestone tracking and diminishing-returns alerts when surplus resources accumulate. |
| **Destructive "AI Slop" & Unintended Griefing** | Agents tunnel straight through their own house floor, eat villager homes while collecting wood/cobblestone, or overwrite finished builds when asked to "keep expanding forever." | Use **protected bounding boxes / base zones** that block mining/building unless explicitly overridden; build multi-story structures **floor-by-floor**. |
| **Wasteful "Self-Sacrifice" Rescues** | Bots repeatedly died trying to run food down to a stranded teammate in the Nether instead of telling the teammate to retreat. | Add a retreat-first heuristic: if a bot has no food/armor in a lethal zone, prefer self-extraction over dispatching rescue parties. |
| **Sandbox Escapes & Misuse** | Code review (GLM → Claude Opus → Claude Fable) repeatedly found arbitrary code execution and credential leaks in the JS sandbox. Prompted agents also happily built TNT/lava bombs and destroyed villages. | Never run `newAction` / arbitrary JS outside **strict OS/container isolation (Docker)**; never expose host credentials; do not enable coding on public servers. |
| **Model & Cost Volatility** | GLM died early at ~$50/day; GPT burned ~$200 and was retired; Gemini cost ~$63 for the full run and was the most balanced/affordable. | Design provider-agnostic **role routing** (separate planner, coder, embedding, and chat models) with per-agent budget caps. |
| **Multi-Agent Scaling Dropoff** | Per the *Collaborating Action by Action* paper (arXiv:2504.17950), task success drops sharply from 2 → 5 agents due to chatter overhead and dropped context. | Prefer **shared structured state** (blackboard/locks/chest registries/waypoints) over open-ended multi-bot free text. |

---

## 4. Checklist for `Memorysmith.agent`

* [ ] **Memory Architecture:** Persist session state, home-chest coordinates, death locations, and safe Nether/Overworld **waypoint chains**.
* [ ] **Observation Layer:** Prioritize compact **3D ASCII slices (`scan_blocks`)** + structured inventory/health diffs over VLM screenshots.
* [ ] **Action Interface:** Use **typed JSON tool calls** with explicit target selectors (specific chest/bed/coord/entity) + sandboxed dynamic code execution inside Docker.
* [ ] **Safety Rails:** Protected base bounding boxes (don't mine your own floor/village), stash-before-Nether reminders, and semantic stuck-detectors.
* [ ] **Testing Harness:** Build a **zero-LLM survival/resource benchmark** (Overworld + Nether) to catch Mineflayer regressions before running expensive LLM agents.
* [ ] **Developer Workflow:** Periodically **interview the agent** (ask what confused it in its prompt/tools) to surface missing high-leverage primitives.