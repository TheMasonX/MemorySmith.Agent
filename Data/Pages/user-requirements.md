# User Requirements

## Architecture hard requirements

These requirements are now treated as binding design guidance for future work:

- ExecutionContext is the canonical runtime state object. It should carry the state that flows through planning, dispatch, evaluation, and replanning instead of relying on loose arguments and repeated state derivation.
- Removal is preferred over deprecation and fallback. The supported architecture should be the modern typed pipeline only; legacy compatibility shims should be removed rather than preserved.
- Planning and replanning should rely on explicit preconditions, postconditions, and structured remediation policies rather than free-text fallbacks.
- Fresh world-state and inventory truth should be treated as prerequisites before plan generation.
- AgentBackgroundService should evolve into an orchestration layer rather than remain the primary owner of runtime policy and side effects.

## Web UI command center

- The web UI is the command center for everything MSA: it must hold what a player needs to work with the bot and what is needed to debug it, including full chat logs, model context and tool use.
- The same information must be available in machine-readable form (REST and the agent's own MCP server) so other agents can work with it. New runtime information should be added to both.
- The dashboard must be able to shut everything down safely (bot, adapter and web app).

## Source context

This guidance was synthesized from the 2026-06-30 external audit set and the human review notes for the current architecture direction.

## Live companion acceptance criteria

Use the 1.16.5 LAN instance with the current Open to LAN port. Try DeepSeek first and use a local model if unavailable. Keep the base MemorySmith repository read-only.

1. Finish multiple prefab blueprints in creative and survival. Verify actual block state, diagnose stalls, and resume partial structures.
2. Gather and craft real materials in survival. Exercise entity interaction, commands, custom blueprints and free-form construction.
3. Ground conversation in the player and relevant nearby entities. Handle varied phrasing, independent activity and cooperative play. Evaluate vision support and durable MemorySmith recall.
4. Keep wiki tasks current with decisions and reproducible live results. Reduce duplicate logic and split large methods while preserving working behavior.
5. Resolve predictable requests locally. Use progressive disclosure for model context and preserve active work across unrelated questions. Handle simple obstacle courses and provide repeatable player-driven probes.
6. Commit milestones locally without pushing.

## Small-house acceptance

Build the furnished small-house blueprint in both Survival and Creative. Wall torches must attach to walls. Verify what is standing in the world. Player-authorized staging may spawn test resources for Leo to mine. Keep survival execution free of cheats and effects. When commands cannot manage the test session, use Computer Use to select the test world and open it to LAN. Prefer structured tool requests and observation-driven plans over phrase matching.
