# Survival audit task synthesis

## Scope

Reviewed the five December 31 audits in [Audits](../Audits). Their findings describe commit `f2c77b4`; the working head when this board was assembled was `31e59f8`. The task scopes are proposed work, and each implementation starts by checking the current call paths and existing tests. The audits are historical evidence. No new live Survival success is claimed here.

## Sources

- [Path to beating Survival](../Audits/MemorySmith-Agent-path-to-beating-Survival.md) supplies F1–F10 and WP0–WP8.
- [Planning, spatial and logistics audit](../Audits/MemorySmith-Agent-audit-2-planning-spatial-logistics.md) supplies P1–P7 and WP9–WP12.
- [Long-term planning research report](../Audits/msa-long-term-planning-and-survival-winning-deep-research-report.md) reconciles the work packages and proposes measurable gates.
- [Mindcraft repository synthesis](../Audits/emergentgarden_mindcraft_series_repo_synthesis.md) supplies observations on skill testing, context and coordination.
- [Mindcraft field guide](../Audits/memorysmith_agent_field_guide_emergentgarden_mindcraft_series.md) supplies failure patterns and design options. Treat claims about external projects as leads for validation.

## Task map

| Work | Tasks |
| --- | --- |
| WP0 — scored harness and CI | TSK-0495, TSK-0444, TSK-0517 |
| WP1 — recipes and tool tiers, F1/F6–F9 | TSK-0496; TSK-0035 and TSK-0117 cover diagnostics and reconciliation |
| WP2 — sources and furnace batches, F2–F5 | TSK-0497, TSK-0498 |
| WP3 — terrain and protected structures, F10 | TSK-0502, TSK-0503, TSK-0507; foundations TSK-0464 and TSK-0465 |
| WP4 — reflexes and shelter | TSK-0501, TSK-0258, TSK-0311, TSK-0492, TSK-0493 |
| WP5 — food and recovery | TSK-0508, TSK-0509, TSK-0511 |
| WP6 — campaign progression | TSK-0500; TSK-0494 covers the player-facing plan interface |
| WP7 — Nether | TSK-0512, TSK-0513 |
| WP8 — stronghold and End | TSK-0514, TSK-0515 |
| WP9 — goal stack, P1–P3 | TSK-0499, TSK-0504; TSK-0481, TSK-0479, TSK-0478 cover related failure and evaluator contracts |
| WP10 — spatial queries and memory, P4–P5 | TSK-0505, TSK-0506, TSK-0516; TSK-0152 and TSK-0153 cover World KB writes |
| WP11 — containers, P6 | TSK-0201 and TSK-0206 |
| WP12 — reserves and death, P7 | TSK-0510 and TSK-0511 |

## Delivery order

1. Start the scored harness and CI alongside recipe resolution and resumable goals. Recheck existing fixes before changing code.
2. Complete item-source and smelting chains, safety reflexes and stall detection. Use repeated seeded runs to establish a baseline.
3. Add controlled terrain movement and campaign milestones, then spatial memory and protected zones.
4. Deliver containers, food, beds, reserves and death recovery. Confirm restart and recovery before high-risk expeditions.
5. Attempt Nether and End milestones after the preceding gates are reliable.

## Decisions and boundaries

- Through-wall block search remains configurable and enabled by default. Scored Survival runs reject operator commands, teleporting and creative provisioning. Keep fixture provisioning separate.
- Use bot-owned or explicitly authorized containers. Reserve thresholds and success-rate gates are initial targets to measure and tune.
- Prefer structured observations and on-demand slices. Screenshot planning remains optional under TSK-0204 until a comparison demonstrates value.
- Multi-agent coordination is a future option if multiple bots become a requirement. Prefer structured ownership and shared waypoints to unbounded chat.
- Do not enable arbitrary generated code in the host process. Any future experiment needs explicit scope and OS-level isolation.
- TSK-0488 tracks the authorization review, including the hub. It is separate from Survival command enforcement.

## Evidence

For each task, record current code paths and tests, including evidence when a historical finding no longer reproduces. Behavior gates require harness or live evidence with seeds, outcomes and failure reasons. A single successful run does not establish the proposed multi-run success targets.

