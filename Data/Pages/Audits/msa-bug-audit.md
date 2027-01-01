# MemorySmith.Agent Bug Hunt and Code-Smell Audit

- **Scope:** `D:\@Repos\MemorySmith.Agent` working tree (uncommitted changes from another agent included).
- **Mode:** Read-only. No repo files were modified. This document lives in the session files folder.
- **Status legend:** `Open` = not yet fixed. `Verify` = suspected, needs a reproducing test or caller check before fixing.
- **Rounds:** Round 1 covered the WebSocket transport, the main dispatch loop, and the chat/command path. Round 2 covered the Node adapter crash guards, Agent.Planning chat and LLM logging, Agent.Memory wiki/cache, ActivityLog, and the shutdown endpoint.

Line numbers are approximate and may drift because another agent is editing these files.

## Coverage status (as of Round 4)

Reviewed in Round 4: `ReplanGovernor`, `ActionQueue` (including `ClearAndEnqueue`), `RestMemoryGateway` (read and create paths), `WorldModel.Observe`, `AgentHub`, `Program.cs` auth-gate scope, the dispatch replan flood guard (~2060–2100), `SendEmergencyStop`, and the orphan sweep (~2990–3015).

Still open:
- `AgentBackgroundService.cs` dispatch body from ~2100 to ~2600, and the `PlaceBlock` correlation helpers (~2630–2820).
- Remaining Blazor pages (`Dashboard/`, `Managers/`) beyond the publisher and hub.
- `Scripts/*.ps1` gap files listed under Round 3 (service scripts, `Start-Agent.ps1`, `Verify-AboutDeps.ps1`, and others).
- The mine-loop body in `index.js` after the abort returns.
- Reproduction tests for BUG-1, BUG-2, BUG-3, and BUG-7 (repo is read-only).

## Findings

### Bugs

**BUG-1 — WebSocket retry budget is lifetime-wide, and exhaustion is silent**
- File: `Agent.World.Minecraft/WebSocketBridge.cs`, `RunReceiveLoopWithRetryAsync` (~163–250).
- Problem: `attempt` is a `for` counter that is never reset after a successful reconnect. Three drops across the whole session exhaust the budget. On the 4th drop, the `when (attempt < maxRetries)` filters are false, so the exception escapes the method. The "permanently deaf" `LogError` is never reached. The caller starts the loop with `_ = RunReceiveLoopWithRetryAsync(...)` (~line 87), so the exception is unobserved.
- Fix: reset the attempt counter after a successful reconnect (or use a per-outage counter). Catch and log all exceptions in the outer method so the terminal state is always logged. Log the terminal state for the `WebSocketException` path too.
- Test: fake socket that drops 4 times with reconnects in between. Expect a reconnect on each drop, and a `LogError` on the final unrecoverable drop.
- Status: `Open`. Mechanism confirmed by reading control flow. Reproduction test still needed.

**BUG-2 — A clean server close is terminal and silent**
- File: `Agent.World.Minecraft/WebSocketBridge.cs`, `ReceiveLoopAsync` (~257–285) and `RunReceiveLoopWithRetryAsync`.
- Problem: `ReceiveLoopAsync` returns normally when it receives a `Close` frame, or when the socket state is no longer `Open`. `RunReceiveLoopWithRetryAsync` then hits `return; // Normal completion`, so it never reconnects. The `finally` completes `_inbound`, so the agent goes deaf with no log entry.
- Fix: treat an unexpected server close as a reconnect trigger, and log a warning with the close status and description. Reserve the silent return for shutdown (`ct.IsCancellationRequested`).
- Status: `Open`. Confirmed by reading the code.

**BUG-3 — Multi-byte UTF-8 split across frames is corrupted**
- File: `Agent.World.Minecraft/WebSocketBridge.cs`, `ReceiveLoopAsync` (~268).
- Problem: `Encoding.UTF8.GetString(buffer, 0, result.Count)` is applied to each frame. A multi-byte character split across a frame boundary becomes replacement characters.
- Fix: decode with a stateful `Decoder` (`Encoding.UTF8.GetDecoder()`), or accumulate bytes until `EndOfMessage` and decode once. A `MemoryStream` is the simplest option.
- Status: `Open`. Confirmed by reading the code. Also add a bounded maximum message size (see SMELL-9).

**BUG-4 — Concurrent `SendAsync` on `ClientWebSocket` is unserialized**
- Files: `Agent.World.Minecraft/WebSocketBridge.cs` `SendAsync` (~109–135), `Agent.World.Minecraft/MinecraftAdapter.cs` `SendActionAsync` (~130), `WebUI.Blazor/AgentBackgroundService.cs` `SendEmergencyStop` (~3579–3592).
- Problem: `ClientWebSocket` does not support overlapping sends. There is no `SemaphoreSlim` or similar guard in the send path (grep confirmed none in `Agent.World.Minecraft` or the background service). The emergency stop is fired as `_ = worldAdapter.SendActionAsync(...)`, so it can overlap with normal dispatch sends.
- Fix: add a `SemaphoreSlim(1,1)` around the `SendAsync` body in `WebSocketBridge`, and `await` the emergency-stop send, or observe its faults.
- Status: `Verify`. The race is real in principle, but I have not reproduced it. Confirm the emergency-stop call site and whether dispatch can run during it.

**BUG-5 — Emergency-stop failures are unobserved, and the success log is unconditional**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, `SendEmergencyStop` (~3579–3592).
- Problem: the `_ =` discard means asynchronous send failures are never observed. The "dispatched" info log fires even when the send later fails. The try/catch only covers synchronous throws.
- Fix: await the send inside a `try/catch` that logs at Warning or higher (Rule E-3), and log "dispatched" only after success.
- Status: `Open`.

**BUG-6 — Bot response written to chat history twice**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, chat handler (~1383–1475).
- Problem: the response is appended to `_chatHistory` before the switch (~1388), then again inside `case "command"` (~1436 and ~1462). Both the blocked and allowed branches duplicate entries.
- Fix: record the bot response exactly once, after the switch. Check whether anything depends on the duplicate.
- Status: `Verify` (confirm no consumer depends on the duplicate).

**BUG-7 — Denied-command check is bypassable by whitespace**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, around line 1419.
- Problem: `intent.Item.Split(' ')[0]` splits only on the space character. A tab or other whitespace before the command name evades the check. Namespaced forms (for example `minecraft:op`) are also not normalized.
- Fix: split on any whitespace (`Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)`), strip a leading `/`, and strip any `namespace:` prefix before comparing against `DeniedCommands`.
- Test: `\top foo`, `/OP foo` (case), `minecraft:op foo`, `/  op`.
- Status: `Open`. This is a safety control, so high priority.

**BUG-8 — Connection CTS is disposed under the kick handler**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, `ExecuteAsync` (~515–600) and the kick handler (~747).
- Problem: `_connectionCts` is a `using var` that is disposed at the end of each iteration. The kick handler calls `_connectionCts?.Cancel()` and swallows `ObjectDisposedException`. This works, but it depends on a race.
- Fix: keep the CTS in a field that is replaced under a lock, and cancel through a snapshot taken under that lock.
- Status: `Open`.

**BUG-9 — Clean stream end is reported as a failed connection attempt**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, `ExecuteAsync` (~515–600) with `MonitorAndCancelOnFaultAsync` (~609).
- Problem: the `return; // clean exit` path is effectively unreachable, because the monitor always cancels the shared CTS after `ProcessEventsAsync` ends. A normal end is logged as "Connection attempt N failed" with an `OperationCanceledException`.
- Fix: distinguish a clean end from a cancel, and log an info-level message for a clean end.
- Status: `Open`.

**BUG-10 — Node adapter exits the process on any unhandled rejection**
- File: `MineflayerAdapter/index.js`, `process.on('unhandledRejection')` (~1883–1888) and `uncaughtException` (~1890–1895).
- Problem: every unhandled rejection calls `process.exit(1)` after 500 ms. A single stray rejection (for example, an unhandled pathfinder promise) kills the whole bot and drops the connection. The comment says Node 22+ terminates by default, but the handler here makes termination unconditional.
- Fix: for `unhandledRejection`, log and emit the crash event, and exit only after a threshold (for example 3 in 60 s). Keep immediate exit for `uncaughtException`, which is the right call for corrupt state.
- Status: `Verify`. Check whether any known path produces rejections that currently go unhandled.

**BUG-11 — Dead distance gate in `IsDirectedAtBot`**
- File: `Agent.Planning/ChatInterpreter.cs`, `IsDirectedAtBot` (~112–138).
- Problem: the TSK-0103 distance check is `if (far) return false;` followed by `return false;`. Both branches return the same value, so the gate has no effect. The intended behavior is unclear: either the far-player case should return `true` through another path, or the gate should be removed.
- Fix: decide the intended behavior, then either delete the dead branch or make the far case reach a different decision.
- Status: `Verify` (confirm intended behavior with the chat spec or ADR).

**BUG-12 — Archived LLM logs are gzip files named `.zip`**
- File: `Agent.Planning/LlmContextLogger.cs`, `RotateOldFiles` (~107–130).
- Problem: archives are written with `GZipStream` but saved with a `.zip` extension, so zip tools fail to open them.
- Fix: use `.gz`, or write a real zip with `ZipArchive`. Also parse the date with `DateTime.TryParseExact(..., "yyyy-MM-dd", CultureInfo.InvariantCulture, ...)` instead of culture-sensitive `TryParse`.
- Status: `Open`.

### Risks and reliability

**RISK-1 — `ActivityLog` performs synchronous disk I/O while holding its global lock**
- File: `WebUI.Blazor/Logging/ActivityLog.cs`, `Add` path (~51–55) and `Persist` (~93–).
- Problem: `Persist` calls `File.AppendAllText` inside `lock (_gate)`. Every activity write blocks `Query`, `Get`, and `LatestId` readers, and the dispatch path that writes activity, for the duration of disk I/O.
- Fix: enqueue entries under the lock and persist from a background writer (`Channel<T>` or a single writer thread).
- Status: `Open`.

**RISK-2 — `ActivityLog.Query` copies the whole queue under the lock on every call**
- File: `WebUI.Blazor/Logging/ActivityLog.cs`, `Query` (~67–85).
- Problem: each query copies up to `MaxEntries` (2000) under the lock, then filters. This is cheap at this size but scales poorly, and `Get(id)` is an O(n) scan.
- Fix: index by id (a `Dictionary<long, ...>` or sorted list), or filter under the lock.
- Status: `Open`. Low priority.

**RISK-3 — `ChatInterpreter._lastBotSpoke` is written without synchronization**
- File: `Agent.Planning/ChatInterpreter.cs`, `RecordBotSpoke` (~98) and the read in `IsDirectedAtBot`.
- Problem: `DateTimeOffset` is a 16-byte struct, so a torn read is possible across threads. `RecordBotSpoke` is called from the background service, and reads happen on the chat path.
- Fix: store `UtcTicks` in a `long` and use `Volatile.Read` / `Volatile.Write` or `Interlocked`.
- Status: `Open`. Low risk in practice.

**RISK-4 — LLM context logs store full raw responses in plain text**
- File: `Agent.Planning/LlmContextLogger.cs`, `WriteEntry` and the RESPONSE entry (~60–75).
- Problem: `rawResponse` and the prompt are written verbatim to daily log files. Those prompts can contain player chat. There is no redaction or opt-out visible here.
- Fix: confirm the privacy stance. Add a config flag to disable the logger and a redaction option for chat text.
- Status: `Verify`. Only the write path was reviewed.

**RISK-5 — WebSocket message reassembly has no size cap**
- File: `Agent.World.Minecraft/WebSocketBridge.cs`, `ReceiveLoopAsync` (~261–275).
- Problem: `StringBuilder sb` grows with each frame until `EndOfMessage`. A peer can exhaust memory with one huge message.
- Fix: enforce a max message size (a named constant or option), and close with `MessageTooBig` above it.
- Status: `Open`.

**SEC-1 — Denied-command normalization is duplicated (see DUP-1), and the list can be mutated after startup**
- File: `WebUI.Blazor/Program.cs` (~214–241).
- Problem: the `PostConfigure` callback mutates the set in place. Combined with BUG-7, any change to the denied list depends on load order.
- Status: `Open`. Fix together with BUG-7.

**SEC-2 — `/api/agent/shutdown` is gated only by the `/api` API-key middleware**
- File: `WebUI.Blazor/Program.cs` (~781–782), `WebUI.Blazor/AgentShutdown.cs`.
- Problem: the route is `DisableAntiforgery()` and sits under `/api/*`. The `ApiKeyMiddleware` branch (~533–537) gates it. I have not confirmed how `ApiKeyMiddleware` behaves when `Agent:ApiKey` is empty. If it allows unauthenticated access in that case, any local process can shut the agent down.
- Fix: confirm the empty-key behavior. Add a loopback check or require the key for this route regardless of configuration.
- Status: `Verify`. Priority depends on the empty-key result.

### Duplication

**DUP-1 — Denied-command normalization in two places**
- File: `WebUI.Blazor/Program.cs`, lines ~214–224 (`ChatOptions`) and ~227–241 (`PostConfigure`).
- Fix: one helper that returns a normalized, de-duplicated set.

**DUP-2 — Clear-and-enqueue logic duplicated**
- File: `Agent.Core/Models/ActionQueue.cs`, `ClearAndEnqueue` and `ClearAndEnqueueAsync` (~146–165).
- Fix: have one call the other. Also fix the stale XML example that references `ActionData.Stop()` and `_actionQueue`.

**DUP-3 — Handshake JSON written twice**
- File: `Agent.World.Minecraft/WebSocketBridge.cs`, `ConnectAsync` (~62–85) and the reconnect path (~220–240).
- Fix: extract `SendHandshakeAsync(ClientWebSocket, string, CancellationToken)`.

**DUP-4 — Dashboard push fire-and-forget pattern repeated**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, about 20 sites `_ = PushXToDashboardAsync(...)`, for example ~3616–3700.
- Problem: the pattern repeats, and each method needs to catch and log its own exceptions (Rule E-3). I have not confirmed that every one does.
- Fix: a single `FireAndForget(Func<Task>, string name)` helper that logs faults, and a review of each callee.
- Status: `Verify`.

### Code smells

**SMELL-1 — God class**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, about 3,900 lines and about 68 methods. It mixes chat, dispatch, sweeps, LLM replan, dashboard push, and shutdown.
- Fix: split by responsibility (chat handling, dispatch loop, dashboard publishing, connection lifecycle). Keep the public surface stable.

**SMELL-2 — Denied-command getter allocates on every read**
- File: `WebUI.Blazor/AgentBackgroundService.cs`, `DeniedCommands` (~496–508).
- Problem: a new `HashSet` is built on each access, including once per chat command. The default list also contains duplicates (`/teammsg`, `/tm`, `/w`).
- Fix: build once and cache, and de-duplicate the defaults.

**SMELL-3 — Magic numbers (AGENTS.md "No Magic Numbers")**
- `AgentBackgroundService.cs`: `TimeSpan.FromSeconds(64)` (~526), `TimeSpan.FromSeconds(5)` (~3606), `Task.Delay(50)` and `TimeSpan.FromSeconds(10)` in the dispatch loop.
- `WebSocketBridge.cs`: `retryDelayMs = 5000`, `maxRetries = 3`, `new byte[32_768]`.
- Fix: named constants or `*Options` properties.

**SMELL-4 — Sprint history in comments**
- Files: `AgentBackgroundService.cs` (dispatch loop, roughly 1950–2060), `HtnPlanner.cs` (~186–195), others.
- Problem: long "Sprint NN / TSK-NNNN" narratives. AGENTS.md asks for comments only where clarification is needed, and history belongs in task records.
- Fix: trim to the rationale that still applies.

**SMELL-5 — Mojibake in comments**
- File: `Agent.Planning/HtnPlanner.cs`, lines ~50, ~121, ~131, ~186. Box-drawing and dash characters are double-encoded (cp1252 read as UTF-8).
- Fix: re-save the file as UTF-8 and replace the separator lines with ASCII.

**SMELL-6 — Overlapping `ToolDispatcher.Register` overloads**
- File: `Agent.Tools/ToolDispatcher.cs`, `Register(ITool)` (~54) and `Register(string, ITool)` (~69).
- Problem: the two overloads have different duplicate-handling behavior. One silently overwrites, while the other logs. The log message has an unbalanced bracket (`ToolDispatcher] Register:`).
- Fix: one behavior for both, and fix the bracket.

**SMELL-7 — `WebSocketBridge._ws` is not volatile, and `Dispose` leaves the socket open**
- File: `Agent.World.Minecraft/WebSocketBridge.cs`, field `_ws` and `Dispose` (~691).
- Problem: `_ws` is replaced during reconnect with no memory barrier, and `Dispose` does not dispose the current socket on the close path.
- Fix: `volatile` or a lock, and dispose the socket in `Dispose`.

**SMELL-8 — Dead or redundant control flow**
- `ChatInterpreter.IsDirectedAtBot`: see BUG-11.
- `AgentBackgroundService` dispatch loop: `if (...) { lock(...) ... continue; }` blocks repeat the same "reset planContext, clear pending" sequence four times (~2007–2040). Extract a helper such as `ResetGoalState()`.

**SMELL-9 — Hard-coded text in `ChatInterpreter` regex**
- `ChatInterpreter.cs` `IsDirectCommand` (~170–176) builds a regex from interpolated patterns on every call. It is cached by .NET, so this is low priority, but the static pattern set would be clearer as precompiled `Regex` fields.

**SMELL-10 — Scattered locking and lock ordering**
- `lock` appears across `ActivityLog`, `WorldModel`, `ActionQueue`, `AgentBackgroundService` (`_pendingLock`), and `LlmContextLogger`. No documented lock ordering exists. The dispatch loop takes `_pendingLock` in several places.
- Fix: document lock order and keep lock scopes short (see RISK-1).

## Round 3: deep sweep (eight read-only passes)

Each item has a status. `Verified` means checked against source in round 3. `Sweep` means reported by an explore pass and not re-read. Line numbers are from the dirty working tree.

### Round 3 bugs

- **AB-A-2 (Medium, Bug, Sweep):** `TryCreateGoalFromChatAsync` catch (`WebUI.Blazor/AgentBackgroundService.cs` ~1822–1834) swallows `OperationCanceledException`.
- **AB-B-1 (Medium, Race, Sweep):** after `await planner.PlanAsync`, `_currentGoal` is dereferenced again (~2125–2150). It may be stale or null by then.
- **AB-B-2 (Medium, Race, Sweep):** `_correlatedActions` and `_placeBlockContexts` are mutated separately during dispatch (~2260). A reset can interleave.
- **AB-B-3 (Low, Logic, Sweep):** the orphan cleanup (~2993–3008) filters out IDs that the later `TryGetValue` and grace-period check need, so the one-second grace never applies. Verify by reading the filter.
- **CT-2 (Medium, Logic, Sweep):** unchecked `int` addition for inventory counts (`Agent.Core/Models/WorldState.cs` ~164, `WorldModel.cs` ~164).
- **CT-3 (Medium, Silent-Failure, Verified):** `Agent.World.Minecraft/WebSocketBridge.cs:677` calls `hostileEl.GetBoolean()`, which throws on a non-boolean value. The outer catch drops the whole event.
- **TM-2 (High, Bug, Verified):** `Agent.Tools/ToolDispatcher.cs` ~277–291. When the schema has no `properties`, `ValidateAgainstSchema` returns `null` before the required-field check. Any schema without `properties` accepts unvalidated `required` fields. Fix by checking `required` before returning.
- **TM-1 (Medium, Security; superseded by Round 4 and Round 5):** `Agent.Memory/MemorySmithBlueprintRepository.cs` ~34–36 builds `pageId` from the raw `blueprintId` (`Replace('_','-').ToLowerInvariant()`). This is a memory page ID, not a filesystem path. The filesystem path is built at `:221` and in `MemorySmithItemRegistry.cs` ~148. Round 5 traced the caller chain and set the final severity to Medium.
- **TM-4 (Medium, Bug, Verified):** `Agent.Tools/Tools/MoveToTool.cs:43,49` and `PlaceBlockTool.cs` ~38–44 call `GetInt32()`, which throws on non-integer or out-of-range values. No range checks.
- **TM-7 (Medium, Bug, Sweep):** `Agent.Construction/BlueprintExecutor.cs` ~44–46 has unchecked coordinate arithmetic.
- **PL-6 (Medium, Bug, Sweep):** `Agent.Planning/HtnTaskLibrary.cs` ~375–380 crafts planks when fewer than four exist but gathers logs only when zero logs exist.
- **PL-7 (Medium, Bug, Sweep):** `Agent.Personality/ChatHistory.cs` ~34–70 does not validate `maxTurns`. Zero or negative values throw on `Record`.
- **JS-2 (High, Bug, Sweep):** `MineflayerAdapter/index.js` ~404–405 playerCollect guard has no version-safe fallback chain. This conflicts with the AGENTS.md rule not to simplify that guard.
- **JS-4 (Low, Bug, Downgraded):** the mine-loop early returns (~749–767, ~940–947) emit `mineAborted`, not `mineComplete`. This may be the intended terminal event for aborts. Confirm against `AgentBackgroundService` handling of `MineAbortedEvent` before treating it as a defect.
- **JS-6 (Medium, Security, Sweep):** `index.js` ~1534 `bot.chat(args.message)` relays slash commands. The denied list does not include `/give`. Depends on whether upstream validation blocks slash input.
- **WH-2 (Medium, Logic, Sweep):** with an API key configured, dashboard fetches in `WebUI.Blazor/wwwroot/index.html` (~578–697) do not send `X-Api-Key`, so they receive 401. Verify whether this is intentional.

### Round 3 risks and reliability

- **AB-A-1 (Medium, Silent-Failure, Verified):** `ProcessEventsAsync` default branch (`AgentBackgroundService.cs` ~1082–1088) logs at `Debug`. Rule E-3 requires a Warning. The branch does call `TryRouteAsError`, but unhandled event types should still log at Warning.
- **AB-A-3 (Medium, Race, Sweep):** `SetGoal` and `CancelGoal` mutate `_currentGoal` and related state with no lock shared with `ProcessEventsAsync`, `ChatConsumerAsync`, or `DispatchActionsAsync`.
- **CT-1 (High, Race, Sweep):** `WorldModel.Observe` (~58) stores the caller's observation without copying collections. Verify whether any caller mutates it after the call.
- **CT-4 (Low, Race, Sweep):** `MinecraftAdapter.cs` ~172–181 starts async output reads before handlers are attached.
- **PL-3 (Medium, Race, Verified by sweep):** `_lastBotSpoke` in `ChatInterpreter.cs` (~41, ~98, ~125) is unsynchronized. Same as RISK-3.
- **PL-4 (Medium, Security, Sweep):** player chat and raw LLM output are logged without redaction (`LlmChatInterpreter.cs` ~103–204, `LlmContextLogger.cs` ~32–69).
- **PL-5 (Medium, Silent-Failure, Sweep):** `LlmContextLogger` rotation catch (~132–140) and `LlmEvaluatorImpl` parse catches (~341–359, ~475–479) do not log. Rule E-3 violation.
- **PL-9 (Medium, Risk, Sweep):** HTTP responses not disposed in `AnthropicProvider` (~60), `GeminiProvider` (~73–77), and `OllamaProvider` (~64).
- **PL-1 (High, Rule-Violation, Verified reachable):** `Agent.Planning/ChatConstruction.cs:28` `CreateLayout` constructs `BuildGoal` directly. Called from `AgentBackgroundService.cs:1526`, so it is on the chat path. Violates Rule A-1.
- **TM-3 (Medium, Rule-Violation, Sweep):** `SearchMemoryTool.cs` ~58–60 catches without logging.
- **TM-5 (Medium, Risk, Sweep):** radius bounds in `FindFlatAreaTool`, `WanderTool`, and `QueryEntitiesTool` are incomplete.
- **TM-6 (Medium, Security, Sweep):** `CreatePageTool.cs` ~36–50 has no length or non-empty validation.
- **TM-8 (Medium, Risk, Sweep):** `MemorySmithItemRegistry.cs` ~42–66 cache has no eviction.
- **JS-3 (Medium, Silent-Failure, Sweep):** `index.js` ~321–323 catch does not log.
- **JS-5 (Medium, Risk, Sweep):** smelt `update` listener and timeout are not cleaned up (~1280–1295, ~1625–1634).
- **JS-9 (Low, Risk, Verified):** `index.js` ~1885–1897. Both `unhandledRejection` and `uncaughtException` call `setTimeout(() => process.exit(1), 500)`.
- **JS-1 (High, Rule-Violation, Verified):** `MineflayerAdapter/creativeSupply.js:25` falls back to `bot.chat('/give @s ...')`. AGENTS.md says `/give` fails on LAN worlds.
- **WH-1 (High, Security, Partly verified):** `ApiKeyMiddleware` (read in full) allows loopback requests when `Agent:ApiKey` is empty and `AllowUnauthenticatedApi` is false. Remote requests get 401. Risk applies to any local process, and to a reverse proxy on the same host that makes remote requests look loopback. Not tested. The loopback rule is a deliberate design choice, so rate this as a deployment-topology risk.
- **WH-3 (Medium, Risk, Sweep):** `ActivityLog.Record` holds `_gate` during Persist disk I/O (`ActivityLog`, ~52–57, ~93–106). Same as RISK-1.

### Round 3 smells and duplication

- **AB-B-4 (Low, Smell, Sweep):** `DateTimeOffset.UtcNow` at ~2031 mixed with `_timeProvider.UtcNow`.
- **WH-4 (Low, Smell, Sweep):** silent `/* silent */` catches in `index.html` polling (~1062, ~1156, ~1204, ~1265).
- **WH-5 (Low, Smell, Sweep):** `ActivityChatLogger` wrapper does not implement `IDisposable`. The inner `FileChatLogger` writer may stay open.
- **PL-2 (Medium, Logic, Sweep):** `ChatInterpreter.cs` ~117–135 distance check returns false in both branches. Same as BUG-11.
- **PL-8 (Low, Smell, Sweep):** `GoalFactory.RegisteredGoals` omits the `PlaceBlock:` pattern.
- **PL-10 (Low, Risk, Sweep):** `LlmEvaluatorImpl` ~473–479 `schedule_wake` delay has no range validation.
- **TM-9 (Low, Smell, Sweep):** `ToolDispatcher.cs` ~54 and ~69–75 `Register` overloads behave differently. Log prefix is malformed (`ToolDispatcher]`).
- **TM-10 (Low, Duplication, Sweep):** `CraftItemTool`, `FurnaceTool`, and `MineBlockTool` duplicate unchecked count parsing.
- **TM-11 (Low, Logic, Sweep):** `BlockState` record compares `Properties` dictionaries by reference.
- **TM-12 (Low, Bug, Sweep):** `SessionFacts` slug has no length cap.
- **JS-7 (Low, Smell, Sweep):** magic numbers remain in `index.js` (~63–75, 822, 836, 945, 1280, 1454, 1526, 1896). Violates the no-magic-numbers rule.
- **JS-8 (Low, Test-Gap, Sweep):** `playerCollectGuard.test.js` asserts source text, not behavior.

### Round 3 scripts and tests

- **SC-1 (Medium, Sweep):** `Scripts/Start-Mineflayer.ps1:9` hard-codes `MC_USERNAME='Leo'`.
- **SC-2 (Medium, Security, Sweep):** `Scripts/Decode-AllBase64.ps1` hard-codes the repo path and overwrites `.cs` files that decode as Base64. Ad-hoc artifact. Consider removing it from the repo.
- **SC-3 (Low, Sweep):** machine-specific default paths in `Deploy-WorldWiki.ps1` and `Deploy-CodebaseWiki.ps1`.
- **SC-4 (Low, Bug, Sweep):** `Scripts/Deploy-Agent.ps1:26–32` treats any `/health` success as this agent, then posts shutdown. Verify whether `/health` identifies the service.
- **SC-5 (Low, Smell, Sweep):** catch-all in `Test-AgentUp` (`Deploy-Agent.ps1:31`).
- **SC-6 to SC-8 (Low, Test-Gap, Sweep):** `WebSocketBridgeTests`, `ChatInterpreterTests`, `ToolDispatcherTests`, and `AgentShutdownTests` do not cover BUG-1, BUG-2, BUG-3, or BUG-7.
- **SC-9 (Low, Hygiene, Sweep):** `.vscode/settings.json` has SonarLint project identifiers.
- **SC-10 (Low, Hygiene, Sweep):** `Directory.Build.props` exempts NU1903 from warnings-as-errors.

### Round 3 coverage still open

- Scripts gap: `Invoke-SecretScan.ps1`, `Invoke-PackageVetting.ps1`, `Verify-AboutDeps.ps1`, `Test-TaskRecords.ps1`, `Triage-BacklogTasks.ps1`, `Normalize-TaskRecords.ps1`, `Create-DebugTasks.ps1`, `Start-Agent.ps1`, the service scripts, and `.github/skills/debug-msa/scripts/Get-MSA-Logs.ps1` were not fully read. The `logs\*.ps1` files are reported as both present and absent. Confirm with `git ls-files`.
- `AgentBackgroundService.cs` dispatch loop from ~1950, the emergency-stop overlap, and the `ClearAndEnqueue` sync variant.
- `ReplanGovernor`, `WorldModel` locking, and `RestMemoryGateway` retry behavior.
- Blazor dashboard and SignalR hub.

## Round 4: targeted re-audit (current working tree)

Working tree moved since Round 3. Newer uncommitted files include `WebUI.Blazor/AgentShutdown.cs`, `Scripts/Deploy-Agent.ps1`, and `MemorySmith.Agent.Tests/AgentShutdownTests.cs`. Line numbers below are from this pass.

### Round 4 new findings

- **DISP-1 (Medium, Bug + Rule E-3, Verified):** `AgentBackgroundService.SendEmergencyStop` (~3579–3590) calls `_ = worldAdapter.SendActionAsync(...)`. The returned task is discarded, so async send failures are never observed and the `try/catch` cannot catch them. The catch logs at Debug, and the success log claims the stop was "dispatched" even when it wasn't. Fix: await or observe the task and log failures at Warning. Callers at ~388, ~1805 are fire-and-forget. This also weakens the BUG-4 concern.
- **DISP-2 (Low, Logic, Verified; upgrades AB-B-3):** orphan sweep (`SweepTimedOutActions`, ~2992–3015). The filter `.Where(kv => !_correlatedActions.ContainsKey(kv.Key))` only selects IDs that are absent from `_correlatedActions`. The later `_correlatedActions.TryGetValue(id, ...)` therefore always fails, so the one-second `orphanCutoff` grace never applies. The comment says the grace prevents a race, but the race it describes cannot happen with this filter. Fix: either drop the filter and keep the grace check, or remove the grace and the dead branch.
- **RMG-1 (Medium, Silent-Failure, Verified):** `RestMemoryGateway.GetPageAsync` (~96–102) returns `null` on any non-success HTTP status with no log. An outage or 500 therefore reads as "page not found", and blueprint and item lookups fall back as if the page were absent. Fix: log non-success statuses at Warning and consider distinguishing 404 from other failures.
- **RG-1 (Low, Smell + Doc drift, Verified):** `ReplanGovernor.cs` header doc says the graduated delays are `[10, 20, 30, 60]`. The code uses `[5, 10, 20, 30]` (Sprint 52). The backoff index expression `Math.Min(Math.Max(0, _stallAttempt - 1), ...)` is copied three times (`CurrentStallDelay`, `Evaluate`, `TryAutoRecover`). `Evaluate` auto-recovery sets `_lastFingerprint = planFingerprint`, while `TryAutoRecover` sets it to `null`. These are two recovery paths with different semantics. Fix: extract one `CurrentStallTimeout()` helper and pick one recovery path.
- **SEC-3 (Medium, Security, Verified):** `WebUI.Blazor/AgentHub.cs` is mapped at `/agent-hub` (`Program.cs:650`). The `/api` and `/mcp` ApiKey gate does not cover it, and the hub has no `[Authorize]`. `OnConnectedAsync` adds every client to the `dashboard` group. `SnapshotUpdated` broadcasts (`AgentBackgroundService.cs:3662`, `Managers/DashboardPublisherImpl.cs:114`) therefore reach any client that can reach the port, regardless of `Agent:ApiKey`. Read-only, but the payload includes dashboard state and chat-related data. Fix: require the API key or an authenticated principal on hub connect, or confirm the snapshot payload is safe to expose.
- **WH-2 (Medium, Logic, Verified; upgraded from Sweep):** `ApiKeyMiddleware` has no GET exemption, and every `/api/*` path is gated (`Program.cs:535–537`). The dashboard's read calls (`/api/goals` 789, `/api/agent/status` 927, `/api/agent/queue` 1034, `/api/dashboard/timeline` 1199) send no `X-Api-Key`. Once `Agent:ApiKey` is set, the dashboard's read path returns 401. The dashboard authenticates writes with an antiforgery token (`antiforgeryHeaders`), not the key. Fix: add the key to the dashboard fetch helper, or document that the dashboard requires the key to be unset.
- **CT-1 (Low, Race, Downgraded):** `WorldModel.Observe` (~58) deep-copies `Inventory` (Sprint 25 P1-A). `_observed` still holds the caller's reference, and `RecentObservations` is passed through uncopied. Verify the type of `RecentObservations` before treating it as a race.
- **TM-1 (Medium, Security; reclassified from High in Round 5, see Round 5 for the caller chain):** `MemorySmithBlueprintRepository.cs:35` and `MemorySmithItemRegistry.cs:51` only apply `Replace('_','-').ToLowerInvariant()`. Nothing strips `..`, `/`, or `\`. The slug then reaches `Path.Combine` at `MemorySmithBlueprintRepository.cs:221` and `MemorySmithItemRegistry.cs:148`. `IntentDraft.Blueprint` is LLM output. Impact is limited to reading `.md` files, but the content flows into the planner. Fix: allow only `^[a-z0-9-]+$` before path composition, and reject otherwise.
- **JS-6 (Medium, Security, Still open):** the adapter's chat action at `MineflayerAdapter/index.js:1534` is `bot.chat(args.message ?? '')` with no slash filter. The denied-pattern list at ~654–659 filters output messages, not outgoing `/give` or `/op`. Whether the LLM can reach this action with a slash command is unverified. Fix: reject or allowlist outgoing slash commands in the adapter.
- **SC-11 (Low, Hygiene, Verified):** one-off Python patch scripts are tracked under `Scripts/` (`apply_htn_v2.py`, `edit_htntasklibrary.py`, `final_fix.py`, `final_fix2.py`, `fix_syntax.py`, `Fix-CorruptedTasks.py`). They are ad-hoc artifacts. Consider deleting them or moving them to a dated archive folder.
- **SC-12 (Low, Resolved):** `logs\*.ps1` is not tracked by git (`git ls-files` shows no `logs` entries). The Round 3 conflict is resolved, but check whether those files are local-only artifacts.

### Round 4 still open

- The Blazor `Dashboard/` and `Managers/` code beyond the publisher and hub.
- The Round 3 scripts gap, and the mine-loop body in `index.js` after the abort returns.

## Round 5: dispatch, PlaceBlock, and script sweep

### Reviewed with no new bug

- **Dispatch body** (`AgentBackgroundService.cs` ~2100–2600): no new defects beyond DISP-1 and DISP-2. The evaluator circuit breaker (~2327–2390, 3 failures, 5-minute cooldown) and the stall path (~2110–2140) behave as designed.
- **`_preDispatchSnapshot = _worldState`** (~2287): not a bug. `WorldState` is an immutable record, and every update uses `with`, so the reference is a safe snapshot.
- **PlaceBlock helpers** (`AdvanceBuildCheckpoint`, `RecordActionResult`, timeout and auto-skip at ~2925–2965): no new findings. The `_placeBlockContexts` entry is intentionally kept for late events (~2960).
- **Mine-loop terminal events** (`index.js` ~740–955): `mineComplete` is emitted on the normal path (~951–955). `mineAborted` is emitted on each early return (~769, ~806, ~932). The C# side handles `MineAbortedEvent` at `AgentBackgroundService.cs:881`, so the terminal-event contract holds for the paths read. Not every return was traced individually.

### Round 5 new findings

- **SEC-4 (Medium, Security, Verified):** the LLM intent path sends slash commands (`AgentBackgroundService.cs` ~1412–1433). The only guard is `DefaultDeniedCommands` (~470–486), an exact match on the first token. Aliases bypass it: `/tp` (alias of the listed `/teleport`), `/give`, `/clear`, `/xp`, `/effect`, `/data`, `/enchant`, `/attribute`, and `/item` are not listed. Permission gating on the server may limit real impact on LAN, but the bot can be OP on dedicated servers. Fix: use an allowlist of permitted commands, or normalize aliases before the denylist check.
- **JS-6 (Medium, Security; partly mitigated, updated in Round 5):** the C# relay guard for LLM chunks that start with `/` (`AgentBackgroundService.cs` ~1748–1752) mitigates the main path. The adapter still has no slash check: `index.js` ~318–324 queues slash chat through `enqueueCommand` but still sends it, and `index.js` ~1520–1534 calls `bot.chat(args.message ?? '')` directly. `Agent.Tools/Tools/ChatTool.cs` also has no slash check; it trims and caps at 256 characters. Defense-in-depth is missing in the adapter and tool layers.
- **SEC-3 (Low to Medium, Security; corrected in Round 6):** the `/agent-hub` SignalR hub is outside the API-key gate, and `AgentHub.OnConnectedAsync` puts every client in the `dashboard` group. The live broadcast is `AgentStatusUpdate` (`WebUI.Blazor/Dtos.cs`), sent from `AgentBackgroundService.cs` ~3642–3662. It carries health, food, position, inventory, goal, queue depth, nearby entities, block below, the current action's tool and args, and uncertainty. It does NOT carry chat or journal. The Round 5 claim that it sends `RecentChat` and `RecentJournal` was wrong: those fields exist only on `DashboardSnapshot`, which nothing constructs (see DS-1). Severity depends on whether the deployment is loopback-only. Fix: put the hub behind the same auth as `/api`, or restrict the group join to authenticated clients.
- **TM-1 (Medium; caller chain traced in Round 5):** `IntentDraft.Blueprint` (LLM) → `IntentManager.ResolveBlueprint` (`Agent.Planning/IntentManager.cs` ~94–101, alias lookup only, no validation) → `TryBuildGoal` (~84) → `GoalFactory` (~114) → `MemorySmithBlueprintRepository.GetAsync` (~31–35, slug = `Replace('_','-').ToLowerInvariant()`) → `LoadLocalPage` (~221) → `Path.Combine(root, "Data", "Pages", "blueprints", slug + ".md")` → `File.ReadAllText`. A traversal such as `..\..\x` survives the normalization. Impact is limited to reading `.md` files, but the content reaches the planner. `MemorySmithItemRegistry` (~51, ~147–148, ~157) has the same shape. Reachability from in-game chat through the LLM (prompt injection) is still unverified.
- **SC-13 (Medium, Governance, Verified):** `Scripts/Triage-BacklogTasks.ps1` (lines 35, 44, 56, 71, 86, 101, 116) and `Scripts/Normalize-TaskRecords.ps1` (line 63) write task JSON directly with `ConvertTo-Json | Set-Content`. AGENTS.md says task files must only be changed through the MCP task tools, because direct edits bypass schema validation. `Triage-BacklogTasks.ps1` also hard-codes task IDs (`TSK-0146`, and the epic ID around line 29). Fix: route the triage through `memorysmith_task_*` tools, or remove the scripts after their one-off use.
- **SC-14 (Low, Safety, Verified):** `Scripts/Deploy-Agent.ps1` starts the process with `Start-Process -WindowStyle Hidden` (~65). `Scripts/Decode-AllBase64.ps1` uses `Remove-Item -Force` (~46) and overwrites `.cs` files. Several scripts use `Stop-Service -Force`. Fix: add `-WhatIf` or confirmation to destructive steps, and log what is removed.

### Round 5 still open

- Scripts not yet read in full: `Invoke-SecretScan.ps1`, `Invoke-PackageVetting.ps1`, `Verify-AboutDeps.ps1`, `Test-TaskRecords.ps1`, `Start-Agent.ps1`, the service Get, Stop, and Uninstall scripts, and `.github/skills/debug-msa/scripts/Get-MSA-Logs.ps1`.
- `TryLlmReplanOnStallAsync` (~3402–3480): the fire-and-forget `_ =` call needs a check for a catch inside the method.
- Remaining Blazor `Dashboard/` and `Managers/` code beyond the publisher and hub.
- Whether the Round 3 `Scripts/Start-Mineflayer.ps1` and `Decode-AllBase64.ps1` findings still hold after the working-tree changes.

## Round 6: script sweep and service scripts

### Reviewed with no defect

- `Scripts/Verify-AboutDeps.ps1`: stale entries warn only, which is by design.
- `.github/skills/debug-msa/scripts/Get-MSA-Logs.ps1`: `Read-FileLines` uses shared-read, which is correct for log files locked by the running agent.
- `WebUI.Blazor/Dashboard/DashboardLogSink.cs`: clean.
- `AgentBackgroundService.TryLlmReplanOnStallAsync` (~3402–3495): the catch logs at Warning and handles `OperationCanceled`. This closes the Round 5 open item.

### Round 6 new findings

- **DEP-1 (Medium, Bug, Verified against middleware):** `Scripts/Deploy-Agent.ps1` (~36) posts to `$Url/api/agent/shutdown` with no `X-Api-Key` header. `ApiKeyMiddleware` gates every `/api/*` route when `Agent:ApiKey` is set, and rejects with 401 (`ApiKeyMiddleware.cs`, `FixedTimeEquals` path). `Invoke-RestMethod` throws under `$ErrorActionPreference='Stop'`, so a deploy against a keyed agent fails with a raw 401 instead of stopping cleanly. Fix: read the key from config or an env var (`Agent__ApiKey`) and send it in `X-Api-Key`.
- **PV-1 (Medium, Fail-open, Security gate):** `Scripts/Invoke-PackageVetting.ps1` does not check `$LASTEXITCODE` after `dotnet list package --vulnerable` or `--deprecated`. If the output matches neither the "No ... found" text nor the "has known vulnerable" or "is deprecated" text, control falls through to the per-project loop. If that also finds nothing, the script prints "No vulnerable packages found" and passes. A failed restore or a tool error therefore clears the P-3 and P-4 gates. Fix: fail when `$LASTEXITCODE -ne 0`, and treat unparseable output as a failure.
- **SS-1 (Medium, Fail-open):** `Scripts/Invoke-SecretScan.ps1` `-ScanAll` mode breaks after 500 files (`if ($fileCount -ge 500) { break }`) with no warning. A full CI scan can skip most of the repo and still pass. Fix: remove the cap, or make it a named constant and fail or warn when it is hit.
- **SS-2 (Low, Dead config):** `$skipExtensions` (`.md`, `.txt`, `.html`, `.css`) is declared but never used. The comment says those files are scanned at lower priority, but nothing implements that. Fix: implement the lower-priority pass, or delete the variable and the comment.
- **SS-3 (Low, Accuracy):** the line-number lookup matches the first 20 characters of each finding and reports the first line with that prefix, so the reported line can be wrong. `$matches` also shadows PowerShell's automatic `$matches`. Fix: use the match index to derive the line number, and rename the variable.
- **SC-15 (Low, Bug):** `Scripts/Uninstall-CodebaseWikiService.ps1` runs `& dotnet $appDll uninstall` and prints "Uninstalled" without checking `$LASTEXITCODE`. `Scripts/Stop-CodebaseWikiService.ps1` ignores the return value of `WaitForStatus`, so it reports "Stopped" even on timeout. Fix: check the exit code and the wait result, and fail loudly.
- **SC-16 (Low, Governance):** `Scripts/Create-DebugTasks.ps1` is a Sprint 37 one-off. It hard-codes `http://localhost:6868`, which differs from the `Deploy-Agent` default of 54541. It posts to `/api/tasks` directly, outside the MCP task tools, and sends fields outside the schema (`type: "Bug"`, `assigneeMode`, `reporter`). It bypasses AGENTS.md task governance. Fix: delete it after use, or move it to the MCP task tools.
- **TR-1 (Low, Gap):** `Scripts/Test-TaskRecords.ps1` does not check the AGENTS.md required fields `type`, `description`, `createdAtUtc`, `updatedAtUtc`, and `revision`. It also accepts `TSK-\d{4,}`, while AGENTS.md requires `^TSK-\d{4}$` for new tasks. The CI gate is therefore weaker than the written contract.

### Round 6 manager findings

- **ARCH-1 (Medium, Dead code, Verified):** the six runtime managers are registered in DI (`WebUI.Blazor/Program.cs` ~420–450) and bundled into the `AgentRuntime` record (`Agent.Core/Runtime/AgentRuntime.cs`). No production code outside the registration resolves `AgentRuntime` or calls the managers. Test coverage exists only as unit tests of the managers in isolation (`MemorySmith.Agent.Tests/Sprint57ExecutionContextTests.cs` ~345–406, `Sprint36Tests.cs`). Those tests pin the managers' standalone behavior, so they do not show the runtime uses them. `AgentBackgroundService` still does all of the work itself. In particular, `StateManagerImpl` is never fed `Apply` calls, so its `Current` stays at `new WorldState()`. Effects: the decomposition is incomplete, the managers are misleading to maintainers, and any future caller would read empty state. Fix: either wire `AgentBackgroundService` to the managers as the Sprint 40 plan intends, or remove the unused registrations and record the decision. Note: check the test projects before deleting, since no test project was found by the grep path.
- **DUP-5 (Medium, Duplication, Verified):** two producers build the same `AgentStatusUpdate` for `SnapshotUpdated`. The live one is `AgentBackgroundService.cs` ~3642–3662 (uses `_queue.Count`, `CurrentAction`, `Uncertainty`). The other is `DashboardPublisherImpl.PublishStatusAsync` (~96–114), which is stale: it hard-codes `QueuedActions: 0`, omits `CurrentAction` and `Uncertainty`, and derives `Status` from `AgentId`. Two copies will drift. Fix: keep one publisher.
- **DS-1 (Low, Dead code, Verified):** `WebUI.Blazor/Dashboard/Contracts/DashboardSnapshot.cs` (with `ChatMessageSnapshot` and `JournalEntrySnapshot`) is never constructed. Delete it, or wire it up deliberately with the SEC-3 auth fix.
- **MGR-1 (Medium, Design ambiguity, Verify caller; partly pinned by test):** `Sprint57ExecutionContextTests.PlanningManagerImpl_PreconditionFailed_ReturnsEmptyPlan` asserts that the empty plan is the intended result. That makes the behavior deliberate, so the defect is the ambiguity, not the return value. An empty plan is also what a finished goal looks like, and nothing in the type says "blocked". `PlanningManagerImpl.PlanAsync(ExecutionContext)` (~52–75) returns `new ActionPlan(goal.Name, goal.Phases, [])` when a precondition fails. The comment says callers should treat this as "blocked, not failed", but an empty plan is also what a finished goal looks like. Whether the caller can tell them apart is unverified. Fix: return an explicit blocked result, or a reason on `ActionPlan`.
- **MGR-2 (Low, Duplication and bypass):** `PlanningManagerImpl` has two `PlanAsync` overloads. The `IGoal` overload (~38–44) skips the `IGoalPrecondition` check that the `ExecutionContext` overload runs. Any caller on the legacy path bypasses preconditions. Fix: route the legacy overload through the same check, or mark it `[Obsolete]` per BREAKING_CHANGES.md.
- **MGR-3 (Medium, Stub, Rule E-3 borderline):** `RecoveryManagerImpl.TryRecoverAsync` (both overloads) always returns `false`. The `ExecutionContext` overload logs only at Debug, and the "exhausted" branch logs at Warning. If the manager is ever called, recovery is silently never attempted. Also, `errorMessage[..80]` uses a magic number, which AGENTS.md forbids. Fix: remove the stub until the decomposition lands, or make the stub log at Warning and move `80` to a named constant.
- **MGR-4 (Low, Thread safety, Verify):** `DashboardPublisherImpl` fields (`_currentGoalName`, `_consecutiveFailures`, `_nearbyEntities`, `_blockBelow`) are written from the agent loop and read from the publish path with no lock or `volatile`. `ExecutionManagerImpl._currentGoalId` has the same pattern. Impact is limited to stale dashboard values or a stale GoalId on outcomes, and needs a concurrency check before rating it higher.
- **IntentManagerImpl** (`Managers/IntentManagerImpl.cs`): reviewed. It passes `playerPosition: null` and a constant `DefaultOnlinePlayers = 1`. Both are documented, so the distance gate degrades on purpose. Not a new defect, but it is another reason the managers are not yet trustworthy as live code (see ARCH-1).
- **StateManagerImpl**: reviewed. The lock scope is correct. Clean, apart from being unused (ARCH-1).

### Round 6 script findings

- **SC-17 (Medium, Bug, Verified):** `Deploy-WorldWiki.ps1` installs the service as `"MemorySmith -TestWorld"` (line 60, note the missing space before the dash). `Stop-WorldWikiService.ps1` and `Uninstall-WorldWikiService.ps1` default to `"MemorySmith - World Wiki (TestWorld)"`, and `Get-WorldWikiStatus.ps1` uses the same default. With defaults, stop and uninstall both act on a service that does not exist, so they report "not installed" and leave the real service running. A redeploy then fails at install with a duplicate-service error. Fix: one shared default constant, used by every World Wiki script.
- **SC-15 extended (Low, Bug):** `Uninstall-WorldWikiService.ps1` runs `& dotnet $appDll uninstall` and prints "Uninstalled" with no `$LASTEXITCODE` check. `Stop-WorldWikiService.ps1` ignores the `WaitForStatus` return value, so it reports "Stopped" on timeout. Same defect in `Stop-CodebaseWikiService.ps1` and `Uninstall-CodebaseWikiService.ps1` (SC-15).
- **SC-18 (Low, Dead code):** `Stop-WorldWikiService.ps1` removes `world-wiki.pid`, but `Deploy-WorldWiki.ps1` never writes a PID file (it only writes `world-wiki.port`). Delete the dead branch.
- **SC-19 (Low, Misleading success):** `Start-Mineflayer.ps1` exits 0 with the message "Reusing the existing instance" when the mutex is already held. It does not reuse anything. A caller treats the exit as success and starts nothing. The mutex name is keyed on a port that is hard-coded to 3000. Fix: exit non-zero, or make the message accurate.
- **SEC-5 (Verify, Security):** `Deploy-WorldWiki.ps1` passes `--MemorySmith:Auth:AnonymousAccess Editor`, `OpenLocalEditorCompatibility true`, and `AllowLoopbackBootstrap true` with `SecurityProfile local-dev`. The summary prints a `127.0.0.1` URL, but the `--port` argument does not show whether the listener binds only to loopback. If it binds to all interfaces, anonymous editor access is exposed on the LAN. Verify the bind address against the MemorySmith.App host config before rating it.
- **Deploy-CodebaseWiki.ps1:** read by grep only. Its defaults are `PreferredPort 6868` and `ServiceName "MemorySmith - Agent Wiki"`, and its stop and uninstall paths match the codebase wiki scripts. Its error handling checks `$LASTEXITCODE` on install and publish.

### Round 6 still open

- Blazor `Dashboard/` contracts beyond `DashboardSnapshot.cs` and the hub (the `Dashboard/` folder was otherwise not read).
- Scripts not yet read in full: `Get-WorldWikiStatus.ps1` (grep only), `Get-*Status.ps1` for the other services, `Deploy-CodebaseWiki.ps1` (grep only), `Stop-WorldWikiService.ps1` (read), `Uninstall-WorldWikiService.ps1` (read).
- Whether the managers and `AgentRuntime` are used by test projects (the test paths were not found by the grep).

## Round 7: deep passes (source-level, line-verified)

### Pass 1: world adapter boundary (`Agent.World.Minecraft`, `AgentBackgroundService` connect loop)

- **WS-1 (High, Bug, Verified):** `WebSocketBridge.RunReceiveLoopWithRetryAsync` (~180–252). The retry counter `attempt` never resets after a successful reconnect, so the budget is 3 crashes for the whole adapter lifetime, not per outage. On the final iteration the `catch ... when (attempt < maxRetries)` filters are false, so the `WebSocketException` escapes the `for` loop. The caller is fire-and-forget (`_ = RunReceiveLoopWithRetryAsync(...)`, ~line 92), so nothing observes the fault. The "permanently deaf" `LogError` (~246) is reached only when a reconnect attempt fails on the last iteration, so the crash path skips it and logs nothing (Rule E-3). Fix: reset the budget on a successful reconnect, and observe the task.
- **WS-2 (High, Behavior, Verified):** a socket close is treated as a clean exit. `ReceiveLoopAsync` returns on a Close frame (~line 272), and `RunReceiveLoopWithRetryAsync` returns without reconnecting, completing `_inbound` in its `finally`. `ReceiveAsync` then ends, `ProcessEventsAsync` returns, `MonitorAndCancelOnFaultAsync` cancels the connection token, and `AgentBackgroundService.ExecuteAsync` reaches `return; // clean exit` (~565). The outer reconnect loop (`MaxConnectionAttempts`, ~515) is skipped, the "disconnected" status is never set, and no `AgentStopped` journal entry is written. The agent stops acting while the host keeps running. WS-1 exhaustion takes the same path, because the channel completes normally. Fix: separate user-requested shutdown (`_shutdownRequested` or `stoppingToken`) from adapter loss, and treat adapter loss as a reconnectable failure that sets status and logs.
- **WS-3 (Medium, Silent drop, Verified):** `WebSocketBridge.ParseEvent` routes `disconnected` and `reconnected` (~401–402) through `LogLifecycle`, which logs and returns null. The projector and ABS are never told the bot dropped, so `WorldState` and dashboard status still say connected. Fix: add a typed `AdapterDisconnectedEvent` (and `Reconnected`) and handle both in `WorldStateProjector`.
- **WS-4 (Medium, Data integrity, Verified):** position fields default to 0. `GetInt(root, "x")` (default 0) is used for `spawn`, `move`, `moveComplete`, `blockMined`, `death`, `status`, `blockPlaced`, `wanderComplete`, `wanderFailed`, and `flatAreaFound`. A missing or malformed coordinate becomes (0,0,0) with no log. `mineComplete` (~311–316) falls back to `new Position(0,0,0)` when `blockX` is absent, which is indistinguishable from a real origin. Fix: use `GetIntOrNull` for position fields and a nullable `BlockPosition` for `mineComplete`.
- **WS-5 (Low, Resource, Verified):** `ReceiveLoopAsync` (~265–283) accumulates each multi-frame message into an unbounded `StringBuilder` with no maximum size. A malformed or hostile peer can grow memory without limit. Fix: cap message size and close the socket when it is exceeded.
- **MA-1 (Medium, Bug, Verified):** `MinecraftAdapter.StartNodeProcessAsync` (~128–131) builds `new ProcessStartInfo("node", config.NodeScriptPath)`, which passes the path as a raw argument string. A path containing spaces is split into several arguments and Node cannot find the script. Fix: `psi.ArgumentList.Add(config.NodeScriptPath)`.
- **MA-2 (Low, Rule E-3, Verified):** `WaitForPortAsync` (~193–209) has a bare `catch { await Task.Delay(200, ct); }`. Every exception is swallowed with no log, so a permanent cause (port in use, bad host) shows up only as the final timeout. Fix: log each failure at Debug and carry the last exception into the `TimeoutException`.
- **MA-3 (Low, Magic numbers, Verified):** `DisconnectAsync` (~70–122) uses literal `1000`, `5000`, and `200` (in `WaitForPortAsync`). `NodeExitTimeout` is defined but unused on this path, and the comment says "5 seconds". AGENTS.md requires named constants.
- **MA-4 (Low, Resource, Verified):** `ConnectAsync` assigns a new `WebSocketBridge` on every call without disposing the previous one. Each ABS reconnect attempt (`AgentBackgroundService.cs` ~542) leaks a `ClientWebSocket` until GC. Fix: dispose the old bridge before replacing it.
- **MA-5 (Verify, Security hygiene):** `WS_TOKEN` is set only when `AdapterSecret` is non-empty (~149–151). When it is empty, the parent process's `WS_TOKEN` is inherited by the Node child. Check whether a stale value can leak in.
- **ABS-R1 (Low, Magic number, Verified):** `AgentBackgroundService.ExecuteAsync` (~525) falls back to `TimeSpan.FromSeconds(64)`, a literal not named as a constant.
- **ABS-R2 (Low, Blocking, Verified):** the `finally` in the connect loop calls `DisconnectAsync(CancellationToken.None)` (~595). `DisconnectAsync` blocks the thread with synchronous `WaitForExit(5000)` and `WaitForExit(1000)`, so each failed attempt can hold a pool thread for up to 6 seconds.



### Pass 2: LLM evaluation and chat parsing (`Agent.Planning`)

Files read in full: `LlmEvaluatorImpl.cs`, `LlmChatInterpreter.cs`, `ChatConstruction.cs`. Also the ABS `case "command"` denylist (`AgentBackgroundService.cs` ~1408–1440) and the ABS layout path (~1512–1530).

**Rule A-1 check:** holds. Parsers return `IntentDraft`. `PreferNamedPrefab` only rewrites the draft. The `BuildGoal` in `CreateLayout` is produced in ABS after `IntentManager`, not in a parser (see ARCH-2).

- **LLM-1 (Medium, Behavior, Verified):** `LlmChatInterpreter.TryParseTruncatedJson` hard-codes `confidence = 1.0` and drops `clarificationQuestion`. A truncated low-confidence decision executes without asking, so the `LlmConfidenceThreshold` gate is skipped. Fix: read `confidence` and `clarificationQuestion` with the existing helpers, or treat truncated output as `clarify`.
- **LLM-2 (Medium, Bug, Verified):** brace extraction is greedy and duplicated. `LlmChatInterpreter.BraceRegex` is `\{[\s\S]*\}`, and `LlmEvaluatorImpl.ExtractJson` takes `IndexOf('{')` to `LastIndexOf('}')`. Trailing prose containing `}`, or a second object, makes `JsonDocument.Parse` throw and the whole decision is discarded. Only the chat parser handles code fences, so the two parsers disagree. Fix: one balanced-brace scanner that respects string literals, shared by both.
- **LLM-3 (Low–Medium, Bug, Verified):** `LlmChatInterpreter.GetInt` calls `el.GetInt32()`. A fractional or out-of-range value throws. `ParseDecision` logs a warning (Rule E-3 is satisfied) and returns null, so one bad `count` discards a valid `intent`. Fix: use `TryGetInt32` per field.
- **LLM-4 (Low, Security hardening, Verified):** `AnswerFromWikiAsync` interpolates `article.Title` into `<wiki title="...">` unescaped. A `"` breaks the attribute. The excerpt sanitiser strips only `</wiki`. The wiki is third-party content. The turn is reply-only, which limits the impact. Fix: encode the title and neutralise `<`/`>` in the excerpt.
- **LLM-5 (Medium, Verify):** `InterpretAsync` and `AnswerFromWikiAsync` call `provider.CompleteAsync` with no try/catch. HTTP errors and timeouts propagate. Confirm the ABS caller around `InterpretAsync` catches them. If not, one provider outage stops chat handling for that message.
- **LLM-6 (Medium, Verify, Security):** command validation depends on an exact-match denylist. `LlmChatInterpreter` checks a `command` item only with `effective.Contains(item)`, so `/` passes. The real gate is ABS ~1411–1419: `DeniedCommands.Contains(Item.Split(' ')[0].ToLowerInvariant())`. Any spelling not in the set passes, including namespaced forms (`minecraft:op`) if the server accepts them. Fix: an allowlist of command roots (`^/[a-z]+$` matched exactly), with the denylist kept as a second layer.
- **LLM-7 (Low):** `CleanAnswer` collapses whitespace, then cuts at 400 characters. The cut can land mid-word or mid-URL.
- **LLM-8 (Low, Verify):** the distance gate runs only when `quick is null`. A far-away player whose message the pattern fallback addresses still reaches the LLM. Confirm the intended behaviour.
- **LLM-9 (Low, Performance):** `InterpretAsync` and `ChatConstruction.PreferNamedPrefab` build regexes per call from `Regex.Escape(botName)`. Cache them.
- **LLM-10 (Low, Verify, Overflow):** `ChatConstruction.CreateLayout` computes `c.Key.X - origin.X` unchecked. The `first` cell comes from `GetInt32` with no range limit, while steps are limited to 9 digits. A first cell near `int.MinValue` and a step near `999,999,999` wrap the difference, and `Dimensions` wraps through `Max + 1`. Fix: bound coordinates against the bot position, or compute spans in `long`.
- **EV-1 (Low):** `EvaluationResult.IsSuccess` means different things. "too few outcomes" and "all succeeded" leave it at its default. "provider unavailable", "null response", and parse failures set it to false. Callers that read it as "the evaluation ran" will count provider outages as failures. Verify callers first.
- **EV-2 (Low):** `EvaluateAsync`'s catch maps every non-timeout exception to `FailureReason = "ParseFailure"`, including `HttpRequestException` and provider 5xx. Use a separate reason such as `ProviderError`.
- **EV-3 (Low):** `ParseEvaluationResult` calls `GetBoolean()` on `replan`. A string `"true"` throws, is recorded as `ParseFailure`, and no replan happens. Accept string booleans.
- **EV-4 (Low, Duplication):** `EvaluateAsync` and `EvaluateWithDirectiveAsync` repeat the same three fast-paths and the user-message build. Extract a shared gate.
- **EV-5 (Low):** the two entry points disagree on provider outage. `EvaluateAsync` returns `IsSuccess=false` with a warning. `EvaluateWithDirectiveAsync` returns `Continue` at Debug level.
- **SMELL-LLM-1 (Low):** `AppendGoalContext` detects navigation with `goal.Name.StartsWith("Navigate:")`. Use a type or interface check. `GetFacingSensitiveBlocks` hard-codes about 40 block IDs. Move them to one data constant.
- **SMELL-LLM-2 (Low):** sprint and TSK IDs appear throughout XML and inline comments (for example "Sprint 54 (TSK-0222)"). Keep the rationale and move the history to the changelog.
- **ARCH-2 (Low):** ABS ~1526 calls `ChatConstruction.CreateLayout` directly. Other chat-created goals go through `IntentManager.BuildGoalRequest` and `GoalFactory`. The layout path skips the factory's validation and its `IBlueprintRepository` check. Route it through a `GoalRequest` type.

### Pass 3: world-state projection, model, and diff (`Agent.Core`)

Files read in full: `WorldStateProjector.cs`, `Models/WorldModel.cs`, `Models/WorldStateDiff.cs`, and `Events/WorldEvents.cs` for the event set.

- **PROJ-1 (Medium, Rule E-3, Verified):** `WorldStateProjector.StoreFacts` (~234–417) has a switch with no `default` branch. `Apply`'s `_` arm (~64) routes every unlisted event into it, and those events are dropped with no log. Unhandled types: `ActionStarted`, `ActionProgress`, `ActionFailed`, `ActionCompleted`, `BlockPlaceSkipped`, `MineAborted`, `BlockMineSkipped`, `StopComplete`, `ReachableBlockFound`, `BlocksQueried`, `EntitiesQueried`, `EntityObserved`, `BlockBelowChanged`. The comment at ~415 ("TSK-0117: store diagnostic facts for craft/smelt") is orphaned. Fix: add a `default` that logs at Debug with the type name, and state explicitly which types are intentionally ignored.
- **PROJ-2 (Low, Duplication):** `ApplyCraftComplete` (~157) duplicates `ApplyItemCrafted` (~117). The inline `minecraft:` prefix strip is repeated about six times. Extract one helper.
- **PROJ-3 (Low, Bug risk):** `NormalizeInventory` (~208) builds a case-insensitive dictionary. `ApplyItemConsumed` (~132) and `WorldModel` use the default or a different comparer, so keys can diverge by case. Use one comparer everywhere.
- **WM-1 (Medium, Bug, Verified by reading):** `WorldModel.PredictPlace` uses `GetStrArg(args, "material") ?? GetStrArg(args, "block", "unknown")`. `GetStrArg` never returns null because it defaults to `"unknown"`, so the second operand is dead code. A PlaceBlock call that supplies `block` predicts against `"unknown"`. The doc comment says both keys are accepted. Fix: use a nullable lookup, then fall back. Verify the argument name the dispatcher actually sends.
- **WM-2 (Medium, Bug risk):** `WorldModel.ApplyOutcome` does not strip the `minecraft:` prefix, unlike the projector. Its dictionary also uses the default case-sensitive comparer. The two belief stores can disagree for the same item.
- **WM-3 (Low, No magic numbers):** `WorldModel` has literals `20` (health and food), `50.0` and `20.0` (normalisation), confidences `0.95`, `0.90`, `0.75`, `0.85`, `0.80`, `0.50`, and `0.30`, and the food cost `Food - 1`. Food is not clamped at zero. Name the constants and clamp.
- **WM-4 (Low, Duplication):** `_smeltInputToOutput` duplicates the planner's `SmeltableMapping`. The code comment acknowledges this. The field is declared mid-class. Share one table.
- **WM-5 (Low):** `GetIntArg` narrows with unchecked `(int)l` and `(int)d`. `NaN` becomes 0 and large values wrap.
- **WM-6 (Design note, not a bug):** `Observe` replaces `_belief` wholesale, which discards `ApplyOutcome` effects made since the last observation. Confirm this is intended and document it.
- **DIFF-1 (Medium for AGENTS compliance, Low for behaviour):** `WorldStateDiff.HasPositionMismatch` uses hard-coded tolerances `3`, `2`, and `3`. Name them.
- **DIFF-2 (Low):** `HasInventoryMismatch` returns true for any unexpected change, so the "expected" check is redundant in some cases.
- **DIFF-3 (Low, Bug risk):** `HasUnexpectedChanges` uses `OrdinalIgnoreCase` keys, but the `Dictionary` inputs may be case-sensitive. Casing differences would be reported as mismatches.
- **DIFF-4 (Low, Duplication):** `DescribeMismatches` rebuilds the expected-key set that `HasUnexpectedChanges` already builds.
- **DIFF-5 (Low):** `HealthDelta` is an unbounded `int`. Acceptable, but document the range.

### Pass 4: planning, intent parsing, and aliases (`Agent.Planning`)

Files read in full: `IntentManager.cs`, `HtnPlanner.cs`, `AliasRegistry.cs`.

- **PLAN-1 (Medium, Bug, Verified by reading):** `IntentManager.ParseCommandString` (~122–201) calls `int.Parse` on `\d+` groups with no guard. A value above `int.MaxValue` throws `OverflowException`. The ABS step loop (~1548) has no try and no guard, so one LLM-produced step such as "gather 3000000000 oak_log" discards the whole chat command. `ChatConstruction.cs:37` guards with `\d{9,}`, a magic number. Fix: `int.TryParse` and a logged skip.
- **PLAN-2 (Medium, Rule E-3 rule 3):** the ABS step loop (~1547–1556) silently drops steps where `ParseCommandString` returns null. Log the rejected step text at Warning.
- **PLAN-3 (Medium, Bug risk):** two item-resolution paths diverge. `IntentManager.ResolveItem` (~109–116) does an alias-only lookup and otherwise returns the raw string. `AliasRegistry.TryResolveItem` (~200–245) runs five steps: normalisation, known-ID matching, and fuzzy matching. The same input can resolve to different items. Route both through `AliasRegistry`.
- **PLAN-4 (Low, No magic numbers):** `draft.Count ?? 10` and `?? 1` (IntentManager ~42–61), `Take(2)` (AliasRegistry ~225), `maxResults = 5` (AliasRegistry `Search`), and `health={state.Health}/20` (HtnPlanner ~205–215).
- **PLAN-5 (Medium, Cancellation):** `HtnPlanner.TryLlmFallbackAsync` (~196–227) uses `catch (Exception ex)` with no filter. It swallows `OperationCanceledException`, returns null, and planning continues on other paths. Add `when (!ct.IsCancellationRequested)` or rethrow cancellation.
- **PLAN-6 (Low–Medium, Cancellation):** `HtnPlanner.ReplanAsync` (~279–317) has the same unfiltered catch. It converts cancellation into `ReplanResult.Failure` and logs a Warning.
- **PLAN-7 (Low–Medium, Rule E-3 rule 3):** `ParseLlmActions` (~229–275) `continue`s silently on entries with no `tool` property or a blank one. It also does not check tool names against `_tools`, though the prompt lists them. Log skipped entries and validate names.
- **PLAN-8 (Low, Fragile):** `ReplanAsync` builds a `SimpleGoal` with `_ => false` as its completion predicate. This looks like a placeholder. Mark it or replace it.
- **DUP-6 (Low, Duplication):** alias tables overlap. `plank` and `planks` appear in both `ItemAliases` and `CraftAliases` (AliasRegistry ~25–146, ~110–146). Keep one source.

### Pass 5: memory gateway, blueprints, and wiki (`Agent.Memory`, `Agent.Construction`)

Files read: `MemorySmithBlueprintRepository.cs` (~212–246), `MemorySmithItemRegistry.cs` (~140–150), `RestMemoryGateway.cs` (~59–195), `MinecraftWikiClient.cs` (~28–56, ~110–140), `LocalKnowledgeResolver.cs` (~130–150), `BlueprintParser.cs` (~214–250), `WikiText.cs` and `SessionFacts.cs` (targeted).

- **MSR-1 (Medium, Path traversal, Verify reachability):** `MemorySmithBlueprintRepository.LoadLocalPage` (~219–223) and `MemorySmithItemRegistry.LoadLocalPage` (~145–150) call `Path.Combine(_localPagesRoot, ..., $"{slug}.md")` with no sanitising of `slug` or `rel`. A value such as `..\..\x` may escape the pages root. The `..` check exists only in `RestMemoryGateway.PagePath` (~186–190). Reachability depends on whether the blueprint and item IDs can come from chat or LLM output. Fix: one shared `SafePagePath` helper, used by all three loaders.
- **RGW-2 (Low):** `RestMemoryGateway.UpdatePageAsync` (~166–180) falls back on 404 to `pageId.Replace("-", " ")` as the title. This is a documented upsert, but it can create pages with wrong titles.
- **RGW-3 (Verified OK):** `RestMemoryGateway` catches are typed and filtered, and `EnsureSuccessStatusCode` is used. No silent swallow found.
- **WIKI-1 (Low, No magic numbers):** `WikiText` (~61, ~69, ~71) uses `{3,}`, `maxChars / 2`, and remaining-length arithmetic that can go negative. Name the constants and clamp.
- **WIKI-2 (Low, No magic numbers):** `SessionFacts.cs` (~18–19) has inline literals `{1,60}`, `{1,200}`, and a 100 ms regex timeout. Move them to named constants.
- **MWC-1 (Verified OK):** `MinecraftWikiClient` cache read and write catches log. The stale-cache fallback (~51–56) logs at Warning. No silent swallow found.
- **MWC-2 (Low, Probably safe):** the cache path is a SHA256 of the normalised term. `Normalize` (~67) sanitises the term, so this is likely safe. Confirm.
- **LKR-1 (Verified OK, Low):** `LocalKnowledgeResolver` (~146–148) indexes `candidates[1]`, guarded by `candidates.Count >= 2`. Check that the `AmbiguityThreshold` literal is named.
- **BP-1 (Verified OK, Low):** `BlueprintParser` (~218–236) checks `stripped.Length` before indexing, and `Split('|')` (~243–244) takes `parts[0]`, which always exists. Malformed legend lines hit a bare `continue` with no log (`if (stripped.Length < 3) continue;` and `if (eqIdx < 0) continue;`). Rule E-3 rule 3 applies to these skips: log at Debug with the raw line.
- **WOPT-1 (Not a finding):** `WikiOptions.TimeoutSeconds = 8` and the 30 s `RestMemoryGatewayOptions` are configurable, as are `NotFoundTtlHours` and `CacheTtlHours`.

## Task mapping (MCP task system)

Created as Backlog tasks with labels `audit` and `msa-bug-audit`. Each task description lists its finding IDs and acceptance criteria.

| Task | Priority | Finding IDs |
|------|----------|-------------|
| TSK-0473 | High | BUG-1, BUG-2, WS-1, WS-2, ABS-R2 (overlaps TSK-0396) |
| TSK-0474 | High | MA-1, MA-2, MA-4, MA-5 (overlaps TSK-0436) |
| TSK-0475 | Medium | BUG-3, WS-3, WS-4, WS-5, CT-3, MA-3, ABS-R1, RISK-5 |
| TSK-0476 | High | LLM-1, LLM-2, LLM-3, LLM-5 |
| TSK-0477 | High (security) | BUG-7, LLM-6, LLM-4, SEC-4 |
| TSK-0478 | Medium | EV-1 to EV-5 |
| TSK-0479 | High | PLAN-1, PLAN-2, PLAN-7 |
| TSK-0480 | Medium | PLAN-3, PLAN-4, DUP-6 |
| TSK-0481 | High | PLAN-5, PLAN-6, PLAN-8 |
| TSK-0482 | High | PROJ-1, PROJ-2, PROJ-3, WM-2, DIFF-3 |
| TSK-0483 | High | WM-1 |
| TSK-0484 | Low | WM-3 to WM-6, DIFF-1, DIFF-2, DIFF-4, DIFF-5, WIKI-1, WIKI-2 |
| TSK-0485 | Medium (security) | MSR-1, RGW-2 |
| TSK-0486 | Medium | ARCH-2, LLM-10 |
| TSK-0487 | Medium | BUG-4, BUG-5, BUG-6, BUG-8 to BUG-12, RISK-1 to RISK-4 |
| TSK-0488 | Medium | SEC-1, SEC-2, SEC-3, SEC-5, DEP-1, WH-2 |
| TSK-0489 | Medium | TM-1 to TM-7, CT-1, CT-2, CT-4, RMG-1, RG-1, DISP-1, DISP-2, DS-1 |
| TSK-0490 | Low | DUP-1 to DUP-5, SMELL-1 to SMELL-10, SMELL-LLM-1/2, ARCH-1, MGR-1 to MGR-4, SC-11 to SC-19, PV-1, SS-1 to SS-3, TR-1 |

Verified-OK items (RGW-3, MWC-1, LKR-1, BP-1, `_preDispatchSnapshot`) have no task.

## Live in-game findings (2026-12-31 session, LAN world port 62677)

Evidence: `artifacts/Agent/logs/memorysmith-agent-20261231.log` (21:00–23:00 window, 251 WRN "Held tool cannot harvest cobblestone", 28 WRN "No oak_log found within N blocks", about 1,000 INF AgentBackgroundService lines), plus the LAN probe run after the redeploy.

| ID | Finding | Task |
|----|---------|------|
| LIVE-1 | Mining: held-tool-cannot-harvest retried in a loop. Fixed in `MineflayerAdapter/index.js` (skip with `heldToolCannotHarvest`). Not live-tested. | TSK-0524 |
| LIVE-2 | Gather reports no oak_log nearby. Unknown whether `findBlocks` is limited to loaded chunks. | TSK-0525 |
| LIVE-3 | Build origin is on the bot's own stone, not flat ground. | TSK-0526 |
| LIVE-4 | Game mode flaps and inventory is stale. | TSK-0527 |
| LIVE-5 | INFO log spam from AgentBackgroundService. | TSK-0528 |
| LIVE-6 | PlaceBlock to (142,6,223) timed out after 37s and 36s with no result event. After 3 timeouts the cell was auto-skipped. | TSK-0529 |
| LIVE-7 | Build goal is not resumed after a host restart. Status says Idle. The in-memory-store claim was not verified (see TSK-0530 comment). | TSK-0530 |
| LIVE-8 | Build plan repeats 218 actions (`place×217 → GetStatus`) with no inventory progress. Governor STALLED. A skipped-cell ordering fix is in `Agent.Planning/HtnTaskLibrary.cs` with a regression test. | TSK-0531 |
| LIVE-9 | Perception: no nearby blocks, dropped items, or entity list. Only own position, held item, and players. | TSK-0532 |
| LIVE-10 | Spatial memory: crafting tables placed far away and locations forgotten. | TSK-0533 |
| LIVE-11 | Crafting recipe lookup fails (operator note). | TSK-0534 |
| LIVE-12 | No line-of-sight knowledge of the player. | TSK-0535 |
| LIVE-13 | No ASCII volume scan tool. | TSK-0536 |
| LIVE-14 | Claims not grounded in actions or inventory ("about to get oak_log at N,N,N", "chestplate is inventory"). | TSK-0537 |
| LIVE-15 | Placement outside reach, and repeated cobblestone placement. | TSK-0538 |
| LIVE-16 | Operator chat notes need recording in `Data/Pages/user-requirements.md`. | TSK-0539 |

Open questions: the cause of the PlaceBlock timeouts (stance at (142,6,223), or a stuck adapter promise). Whether `findBlocks` is chunk-limited. The source of gamemode changes (`creativeProvider.js` or `/gamemode`). Leo's "No other players nearby" while the tester was about 125 blocks away (probably outside loaded range, not verified).

## Verification plan for the next agent

1. Write targeted tests first: BUG-1 (retry reset), BUG-2 (clean close reconnects), BUG-3 (split UTF-8), BUG-7 (whitespace and namespace denied commands). Run them with `dotnet test --filter`. Expect failure before the fix.
2. Confirm BUG-4 and BUG-5 by reading `SendEmergencyStop` callers and, if possible, a concurrent send test with a fake socket.
3. Resolve every `Verify` item before changing code. Items: BUG-4, BUG-6, BUG-10, BUG-11, RISK-4, SEC-2, DUP-4.
4. Follow repo rules: no magic numbers, named constants, `using` before the file-scoped namespace, `TreatWarningsAsErrors`, and Rule E-3 for logging on every swallowed exception.
5. Run `pwsh ./Scripts/Test-TaskRecords.ps1` only if `Data/Tasks/` changes.
6. Round 7 items to confirm before fixing:
   - WS-1 and WS-2: a fake socket that sends close, then a final failed attempt. Confirm the retry counter and the clean-exit path.
   - MA-1: a `NodeScriptPath` containing spaces.
   - LLM-1: a truncated low-confidence decision. Confirm it executes without a clarification.
   - LLM-2: a reply containing a `}` after the JSON object.
   - LLM-5: confirm the ABS caller around `InterpretAsync` catches provider exceptions.
   - LLM-6: confirm whether the server accepts namespaced command spellings such as `minecraft:op`.
   - PLAN-1: a unit test with `gather 3000000000 oak_log` through `ParseCommandString`.
   - PROJ-1: confirm the ignored events never need projection. Then add the `default` log.
   - WM-1: confirm the argument name that PlaceBlock dispatches.
   - MSR-1: confirm whether any blueprint or item ID can come from chat or LLM output.
   - EV-1: confirm how callers read `IsSuccess`.

## Changelog

- **Round 1:** BUG-1 through BUG-9, DUP-2, DUP-3 (partial), SMELL-1, SMELL-2, SMELL-3, SMELL-7 (partial).
- **Round 2:** BUG-2, BUG-3 (confirmed), BUG-10, BUG-11, BUG-12, RISK-1 through RISK-5, SEC-1, SEC-2, DUP-1, DUP-4, SMELL-4 through SMELL-10. Corrected BUG-1 detail (the 4th-drop path) and confirmed BUG-4 has no send guard.
- **Round 4:** Re-anchored line numbers to the current working tree. Added DISP-1, DISP-2 (upgrades AB-B-3), RMG-1, RG-1, SEC-3, SC-11, SC-12. Verified WH-2 and upgraded it. Downgraded CT-1 (inventory already copied). Reclassified TM-1 with an explicit LLM-output pathway. Kept JS-6 open. Marked the Round 3 logs-tracking conflict resolved.
 Added AB-*, WH-*, CT-*, PL-*, TM-*, JS-*, and SC-* items. Verified CT-3, TM-2, TM-4, JS-1, JS-9, AB-A-1, PL-1 reachability, and the ApiKeyMiddleware empty-key path. Downgraded JS-4 (abort emits `mineAborted`). Marked TM-1 and WH-1 as needing caller or topology checks. Scripts coverage still incomplete.
- **Round 5:** Reviewed the dispatch body, `_preDispatchSnapshot` (not a bug, since `WorldState` is immutable), and the PlaceBlock helpers with no new defects. Traced the TM-1 caller chain and downgraded TM-1 to Medium. Added SEC-4 (incomplete slash denylist), SC-13 (task JSON written directly by scripts), and SC-14 (destructive script steps). Updated JS-6 (partly mitigated by the C# relay guard). Confirmed SEC-3's payload includes `RecentChat` and `RecentJournal`. Checked the mine-loop terminal events on the paths read.
- **Round 6:** Read the deploy, stop, uninstall, secret-scan, package-vetting, task-record, and debug scripts, plus `DashboardLogSink.cs` and `TryLlmReplanOnStallAsync`. Added DEP-1 (verified against `ApiKeyMiddleware`), PV-1 (fail-open vetting gate), SS-1 through SS-3, SC-15, SC-16, and TR-1. Cleared the stall-replan catch and the log sink.
- **Round 6 correction:** SEC-3 in Round 5 was wrong. The live hub payload is `AgentStatusUpdate` and has no chat or journal fields. `DashboardSnapshot` is dead code. Corrected in place.
- **Round 6 managers and scripts:** Read all six `Managers/*.cs` files and added ARCH-1, DS-1, DUP-5, MGR-1 through MGR-4. Read the World Wiki scripts and added SC-17 (service-name mismatch, Medium), SC-18, SC-19, the SC-15 extension, and SEC-5 (verify). Checked the test project: `Sprint57ExecutionContextTests` covers the managers in isolation, which changes ARCH-1 and MGR-1 wording.
- **Task synthesis:** Grouped the findings into 18 MCP tasks, TSK-0473 to TSK-0490 (Backlog), listed in the Task mapping section. Created through the server's JSON-RPC endpoint, because the harness MCP client failed to initialise. No `Data/Tasks` JSON was hand-edited.
- **Live in-game pass (2026-12-31):** Added LIVE-1 to LIVE-16 from the LAN world session and log window. Created TSK-0529 to TSK-0539 through the JSON-RPC route (the harness MCP client still fails to initialise). Added a correction comment to TSK-0530 because its in-memory-store claim was not verified. Code changes this session: held-tool skip in the adapter, skipped-cell ordering in `HtnTaskLibrary`, and one regression test.
- **Round 7 (passes 1–5):** Added WS-1 to WS-5, MA-1 to MA-5, and ABS-R1 and ABS-R2 for the world adapter. Added LLM-1 to LLM-10, EV-1 to EV-5, SMELL-LLM-1 and SMELL-LLM-2, and ARCH-2 for LLM evaluation and chat parsing. Confirmed Rule A-1 holds. Added PROJ-1 to PROJ-3, WM-1 to WM-6, and DIFF-1 to DIFF-5 for the world-state core. Added PLAN-1 to PLAN-8 and DUP-6 for planning and aliases. Added MSR-1, RGW-2, RGW-3, WIKI-1, WIKI-2, MWC-1, MWC-2, LKR-1, BP-1, and WOPT-1 for memory and blueprints. Verified-OK items are recorded so the next agent does not re-audit them. The repo was not modified.
