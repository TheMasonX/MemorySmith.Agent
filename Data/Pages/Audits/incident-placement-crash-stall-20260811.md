# Minecraft Placement Crash and Stall Incident

**Date reviewed:** 2026-08-11 UTC  
**Task:** TSK-0448  
**Scope:** Latest live-build run, `[BUG]`-tagged chat, host log, adapter log, and LLM context log.

## Executive Summary

The run contains two separate failures and several contract gaps:

1. The adapter restart crashed with `EADDRINUSE` on WebSocket port 3000. The new adapter process exited, while the host and/or an older adapter process could continue to exist in an ambiguous state.
2. Placement was not coordinate-faithful. The agent repeatedly requested higher or forward positions, but the adapter's own prompt contract says that blocks are currently placed at the bot's facing position. The adapter then emitted `blockPlaced` for the requested coordinates without verifying the resulting world block.
3. The host repeatedly deferred completion while inventory was stale and replanned the same `PlaceBlock:cobblestone` goal. This amplified the visible stall and allowed the conversation to continue while physical placement was not under control.
4. The LLM claimed to scan blocks and report them, but the chat path did not establish that a `QueryBlocks` action had executed. The model also lacked the player's position and game mode in its system prompt, despite both being available in runtime state.

## Evidence Timeline

Times below are UTC unless marked otherwise. The host log timestamps are local time and correspond to the same run.

| Time | Evidence | Interpretation |
| --- | --- | --- |
| 02:52:50 | `[BUG] why did you break a block on the way down?` | Movement path caused an unexpected block break during descent. |
| 02:54:19 | `[BUG] No, you were in creative and are again now` | Bot's reported capability/personality did not match observed game mode. |
| 03:01:14, 03:03:19 | `[BUG] No, not a stat us update` | A block/environment request was answered with status information. |
| 03:04:38 | `[BUG] Not reporting in chat, I don't think the agent knows` | The bot did not provide a verified block-scan result. |
| 03:06:15 | Player requested one block higher and two forward. | The placement correction required exact world coordinates. |
| 03:06:21 | Bot sent `Leo has connected to the server.` | Connection/restart activity occurred during the placement sequence. |
| 03:07:16 | `[BUG] This appeared to have crashed you ... 5 cobblestone in a row` | After the crash/restart boundary, placement resumed at the wrong location. |
| 03:07:55-03:10:40 | Bot reported `Sequence:PlaceBlock:cobblestone` stuck with waits of 5s, 10s, 20s, and 30s. | Recovery/backoff was active, but no verified geometric correction occurred. |
| 03:09:44 | `[BUG] ... not a single block at a higher point` | Repeated physical placement contradicted requested Y changes. |
| 03:10:59 | `[BUG] The agent needs my position reported with every chat` | Player coordinates were not visible to the model's conversational context. |
| 03:11:38 | Player said `Stop`; host later logged emergency stop dispatch and `StopCompleteEvent`. | Stop was acknowledged, but it did not prevent the later restart/placement confusion. |
| 03:15:28 | `[BUG] He's stuck or something` | The sequence remained operationally stuck from the user's perspective. |
| 03:24:25 | Adapter log: `process uncaughtException`, `listen EADDRINUSE: address already in use :::3000`, `index.js:125`. | Restarted adapter could not bind its fixed port and exited. |
| 03:27:47, 03:28:33 | `[BUG]` reports that blocks were placed at the bot/behind it and created a gap. | Placement remained relative to facing rather than target coordinates. |

The host log has three configuration/start markers at local `21:46:07`, `21:50:22`, and `22:24:22`. The adapter log for the current date contains only the `03:24:25` crash record, so there is no complete raw adapter trace for the earlier placement actions. The host's confirmed `BlockPlacedEvent` records are therefore the authoritative evidence available for those actions.

## Findings

### P0 - Adapter restart is not single-instance safe

**Evidence:** `MineflayerAdapter/index.js:125` creates `new WebSocketServer({ port: WS_PORT })` during module startup. The adapter log records an uncaught `EADDRINUSE` and the process-level handler schedules `process.exit(1)`.

**Impact:** A restart can kill the newly launched adapter while an old process still owns port 3000. The host can then remain connected to an old process, lose the intended process, or present mixed lifecycle messages. This matches the observed crash boundary and makes subsequent behavior non-reproducible.

**Solution:** Make adapter ownership explicit in `Scripts/Start-Mineflayer.ps1`: discover the existing process by command line and port, perform a health handshake, and reuse or terminate it before starting a replacement. Add a bind-error path that emits a structured fatal reason and exits with a distinct code. The host should treat `adapterCrash` as a transport failure, clear in-flight correlations, and reconnect only after the port owner is known to be ready.

**Acceptance tests:** two concurrent starts result in one healthy adapter; a stale process is detected and handled; a bind failure produces one structured error and no misleading connected state.

### P0 - `PlaceBlock` reports requested coordinates, not verified world coordinates

**Evidence:** `MineflayerAdapter/index.js` navigates near `(x,y,z)`, selects an adjacent reference block, and calls `bot.placeBlock(ref, faceVector)`. It then emits `blockPlaced` with the input `(x,y,z)` without reading `bot.blockAt(targetPos)` after placement. `Agent.Planning/LlmChatInterpreter.cs` explicitly tells the model: `Coordinate-aware placement is under active development. Currently blocks are placed at the bot's current facing position regardless of coordinates.`

**Impact:** The planner and checkpoint system can believe a target was placed while the actual block is at the bot's feet, in front of it, or behind it. Replanning then repeats the same geometric mistake, producing the observed row and gap. The `BlockPlacedEvent` is semantically false when the target differs from the resulting block.

**Solution:** Choose one supported contract and enforce it. The preferred solution is true coordinate placement: navigate to a valid reference position, place against the exact adjacent face, then verify `blockAt(x,y,z).name === material` before emitting `blockPlaced`. On mismatch emit `blockPlaceSkipped` or a new structured `placementMismatch` event containing target and actual coordinates. Remove the prompt admission that coordinates are advisory only after the implementation and tests are complete. For large custom walls, prefer a typed placement sequence or blueprint planner over free-form LLM `nextSteps`.

**Acceptance tests:** placement at an elevated target succeeds only when the target contains the requested block; a blocked or wrong-face placement never emits `blockPlaced`; a mismatch includes target, observed block, and correlation ID; checkpoint advancement occurs only after verification.

### P1 - Stale inventory handling amplifies a physical-action failure

**Evidence:** `WebUI.Blazor/AgentBackgroundService.cs` repeatedly logs `PlaceBlock:cobblestone: IsComplete deferred - inventory stale (awaiting GetStatus)`. The same goal is planned as `[place,GetStatus]` at successive positions while the inventory summary remains unchanged. The host eventually logs completion and then receives placement confirmations, but the user's visible stall lasts through the escalating 5/10/20/30-second recovery messages.

**Impact:** The control loop spends many cycles checking freshness and re-planning around an action whose spatial result is unverified. A stale status is treated as a reason to wait, but there is no equally strong action-result contract for target verification. This increases latency and makes the bot appear stuck even while it continues placing wrong blocks.

**Solution:** Separate inventory freshness from placement completion. Complete a placement action from a verified `BlockPlacedEvent` or mismatch/failure event, not from inventory freshness. Give a pending `GetStatus` a bounded timeout and fail the action with a visible reason when no status arrives. Suppress duplicate plans while a placement correlation is still `Dispatched` or `AwaitingVerification`.

**Acceptance tests:** one placement produces at most one active placement correlation; missing `StatusEvent` fails within the configured action timeout; stale inventory cannot cause duplicate physical placement; a verified placement can complete even when inventory freshness is temporarily delayed.

### P1 - Block-scan requests can become unexecuted LLM claims

**Evidence:** The model response at 03:04 says it will use `QueryBlocks`, but the conversation path in `AgentBackgroundService.HandleChatEventAsync` handles conversational responses separately from action dispatch. The later response claims there is a grass block without a verified scan result. `QueryBlocks` is available in the prompt, but availability alone does not execute it.

**Impact:** The user receives fabricated environment facts, and subsequent placement decisions use an invented reference block. This directly worsens the placement loop.

**Solution:** Do not allow a response to claim an observation before a tool result exists. Parse `nextSteps` into typed action requests only for supported action intents, or add an explicit `QueryBlocks` conversational workflow that executes the query and sends a second response from its result. Include the query result in the next LLM turn and log the correlation between request, tool call, result, and reply.

**Acceptance tests:** a request to scan emits `QueryBlocks`; no scan result means the bot says it has not checked; the response names only blocks returned by the query; a query failure is visible in chat and logs.

### P1 - Player position is available at the event boundary but omitted from the LLM prompt

**Evidence:** `MineflayerAdapter/index.js` sends `playerX/playerY/playerZ`; `WebSocketBridge.cs` maps those fields to `ChatEvent.PlayerPos`; `AgentBackgroundService.cs` passes `chat.PlayerPos` into `InterpretAsync`. However, `LlmChatInterpreter.BuildSystemPrompt` accepts only `botPos` and never includes `playerPosition`. This explains the 03:10:59 report requesting the player's position in every chat.

**Solution:** Add a nullable player-position parameter to prompt construction and render it as a clearly labeled current player position on every non-server chat request. Include it in bot replies through a response-context helper, not by asking the LLM to remember an omitted value. Preserve the distance gate and handle missing player entities explicitly.

**Acceptance tests:** every LLM request with a known player entity contains the rounded player coordinates; missing entities render `unknown`; a chat response can use the coordinates without an additional player-position question.

### P1 - Game-mode capability is not represented in the model context

**Evidence:** The host log records `gameMode=creative creative=true`, while the bot told the player it was in survival. `gameModeState.js` correctly normalizes numeric Mineflayer modes and emits events, and `WorldStateProjector` stores them, but `BuildSystemPrompt` renders no game-mode or capability line.

**Solution:** Add confirmed game mode and capability facts to the system prompt and response context. Treat unknown mode as unknown, never as survival. Make action planning use the same capability snapshot as chat so creative provisioning and survival material requirements cannot diverge.

**Acceptance tests:** creative status produces a creative-aware response; survival status produces a survival-aware response; unknown status never claims either mode; a mode transition is reflected on the next chat request.

### P2 - Movement can break terrain during descent

**Evidence:** The first tagged report says a block was broken while walking down from a short pillar. `MineflayerAdapter/movements.js` creates default pathfinder movements and only sets `canOpenDoors`; it does not configure a no-dig/safe-descent policy.

**Solution:** Use a safe movement profile for ordinary `MoveTo` actions that forbids digging and rejects unsafe drops. Keep digging explicit in `MineBlock`, where the action can report the target and tool. Add a descent preflight that requires a walkable landing surface and emits a movement warning when the requested route would require terrain modification.

**Acceptance tests:** MoveTo never digs; a route with an unsafe drop fails with a structured reason; MineBlock remains permitted to dig its explicit target.

### P2 - The debug skill script is currently unusable

**Evidence:** Every documented invocation of `.github/skills/debug-msa/scripts/Get-MSA-Logs.ps1` fails to parse at line 183: `Write-Warning "Read-FileLines failed for path $path: ..."`. PowerShell interprets the colon after `$path` as an invalid variable reference.

**Solution:** Change the interpolation to `${path}:` (or use a format expression), then add a smoke test that invokes `-Tail`, `-AppStart`, and each log source against a temporary fixture. Until fixed, direct shared-read filtering is required for incident response.

## Recommended Delivery Order

1. Fix single-instance adapter startup and host handling of `adapterCrash`.
2. Make placement coordinate-faithful and verify the target before emitting `blockPlaced`.
3. Add placement correlation states and bounded stale-status handling to prevent duplicate actions.
4. Execute and verify `QueryBlocks` before making environment claims.
5. Add player position and game mode to the LLM prompt and every response context.
6. Harden ordinary movement against digging and unsafe descent.
7. Repair and smoke-test `Get-MSA-Logs.ps1`.

## Evidence Files

- `WebUI.Blazor/logs/chat/chat-2026-08-11.log`
- `WebUI.Blazor/logs/memorysmith-agent-20260810.log`
- `WebUI.Blazor/logs/adapter-2026-08-11.log`
- `WebUI.Blazor/logs/llm-context/llm-context-2026-08-11.log`
- `MineflayerAdapter/index.js`
- `MineflayerAdapter/movements.js`
- `Agent.Planning/LlmChatInterpreter.cs`
- `Agent.World.Minecraft/WebSocketBridge.cs`
- `WebUI.Blazor/AgentBackgroundService.cs`
- `.github/skills/debug-msa/scripts/Get-MSA-Logs.ps1`
