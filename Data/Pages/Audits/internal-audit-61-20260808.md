# Internal Codebase Audit - Sprint 61

**Date:** 2026-08-08  
**Repository:** `MemorySmith.Agent`  
**Scope:** Full repository review across runtime, core models, planning, tools, memory, Minecraft transport, Mineflayer adapter, WebUI, tests, scripts, configuration, and task/documentation surfaces.  
**Method:** Default-path evidence review with targeted source reads, current task-record deduplication, and an independent candidate pass.  
**Status:** Peer-reviewed final audit.  
**Constraint:** Research-only. No source implementation changes were made for this audit.

## Executive Summary

The current checkout has no unconditional P0 issue, but it retains several P1 reliability and security risks at live boundaries. The highest-risk cluster is the autonomous runtime boundary: three of four long-running workers are not supervised by the cancellation wrapper, emergency-stop delivery is unobserved, the SignalR dashboard hub is outside the API-key middleware, and the adapter command socket is fail-open when no token is configured. The adapter/runtime contract also remains incomplete: reconnect backoff resets on every attempt, collected item names resolve to `unknown`, mined inventory can be counted through two independent event paths, and the definitive `mineComplete` event is parsed but not consumed by the active service.

The audit also found architectural and diagnostic debt rather than immediate crashes. `AgentRuntime` and its manager implementations are registered but not used by `AgentBackgroundService`; dashboard publishing has two live/dead surfaces; `/api/about` still advertises Sprint 55 metadata; tool schema parsing is repeated on every dispatch; and several boundary failures are flattened into null or generic failure results. Existing task coverage is substantial, but some records are stale, marked Done while the defect remains observable, or broad enough that the concrete acceptance criteria need enrichment.

## Severity Summary

| Severity | Findings | Meaning |
|:--:|--:|--|
| P0 | 0 | No confirmed critical outage, destructive behavior, or direct compromise found in this pass. |
| P1 | 7 | Significant security, lifecycle, correctness, or recovery defects in active paths. |
| P2 | 9 | Architectural, diagnostic, performance, contract, or test gaps with bounded immediate impact. |
| P3 | 0 | No standalone low-impact finding retained after deduplication. |

## P1 Findings

### AUD-61-001 - Asymmetric worker fault supervision can strand a connection

**Evidence:** `WebUI.Blazor/AgentBackgroundService.cs`, `ExecuteAsync`, `MonitorAndCancelOnFaultAsync`. `ProcessEventsAsync` is passed through `MonitorAndCancelOnFaultAsync`, while `DispatchActionsAsync`, `ChatConsumerAsync`, and `InventorySyncLoopAsync` are passed directly to `Task.WhenAll`.

**Behavior:** If one of the three direct workers faults, the shared `connectionCts` is not cancelled by that worker. The other long-running loops can continue waiting or processing until they independently observe an error or shutdown. Reconnection and disconnect cleanup are reached only after `Task.WhenAll` completes or the outer attempt fails, so a worker fault can leave the service in a partially alive connection state.

**Impact:** Stalled action dispatch, delayed reconnection, incomplete cleanup, and misleading health state. This is distinct from the completed `TSK-0139` exception-unwrapping fix: the issue is cancellation ownership, not exception formatting.

**Cheap check:** Inject a worker that throws after connection, keep the other workers blocked on their cancellation tokens, and assert that the connection CTS is cancelled promptly and the adapter enters cleanup/reconnect.

**Task coverage:** Related but not complete: `TSK-0413` (lifecycle health contracts), `TSK-0415` (boundary failure contracts), and `TSK-0416` (scenario regression support). New focused task recommended after council review.

### AUD-61-002 - SignalR dashboard hub has no API-key or authorization gate

**Evidence:** `WebUI.Blazor/Program.cs`, `app.UseWhen` and `app.MapHub<AgentHub>`, plus `WebUI.Blazor/AgentHub.cs/OnConnectedAsync`. `/api/*` is routed through `ApiKeyMiddleware`, but `/agent-hub` is mapped separately and `AgentHub` adds every connection to the `dashboard` group without checking identity or API key.

**Behavior:** A network client that can reach the host can subscribe to live status, inventory, position, goals, and chat events without the REST API key. The hub is deliberately exempted from antiforgery, which does not provide authentication.

**Impact:** Unauthorized information disclosure on LAN or any exposed deployment. The hub does not currently expose command methods, so this is classified as P1 disclosure rather than confirmed remote control.

**Cheap check:** Start the host with a configured API key and POST `/agent-hub/negotiate` without `X-Api-Key`; the connection should be rejected but the current mapping has no such gate.

**Task coverage:** `TSK-0181` exists, is Backlog, and is marked Critical. Enrich it with current middleware and hub evidence and an integration acceptance test.

### AUD-61-003 - `/api/agent/stop` is a success-only placeholder and emergency-stop delivery is unobserved

**Evidence:** `WebUI.Blazor/Program.cs`, `/api/agent/connect` and `/api/agent/stop` routes return static `{ Status = ... }` objects. The actual cancellation path is `AgentBackgroundService.CancelGoal`, which calls `SendEmergencyStop`. `SendEmergencyStop` discards `worldAdapter.SendActionAsync(...)` with `_ =`, so its `try/catch` cannot observe asynchronous send failures.

**Behavior:** An authenticated caller can receive `{"Status":"stopped"}` while the current goal, queue, and adapter action continue. The neighboring connect route similarly reports connected without invoking a connection operation. Even the internal stop path can log “dispatched” before an asynchronous send has succeeded.

**Impact:** False control-plane acknowledgements and unsafe operator assumptions during cancellation or emergency-stop workflows. `[PR]` The emergency-stop delivery defect is P1; the static `/api/agent/connect` and `/api/agent/stop` route semantics are a separate P2 control-surface defect until those routes are confirmed as supported operator APIs.

**Cheap check:** Run the host with a fake adapter, invoke `/api/agent/stop`, and assert that the current goal is cancelled, the queue is cleared, and a stop action is actually delivered or a failure is reported.

**Task coverage:** No focused current task was found. `TSK-0119` is Done but covers `ClearAndEnqueueAsync`, not these routes or the direct unobserved send. Create a focused task for endpoint semantics and asynchronous stop acknowledgement.

### AUD-61-004 - Inventory collection identity and idempotency remain incorrect

**Evidence:** `MineflayerAdapter/index.js/playerCollect` reads `entity?.metadata?.name`; Mineflayer metadata is an array in the supported event shape, so normal drops fall through to `unknown`. Independently, `Agent.Core/WorldStateProjector.cs/ApplyBlockMined` increments the inventory and `ApplyItemCollected` increments it again. The projector comments explicitly accept this double-counting tradeoff. `TSK-0096` is marked Done even though the two live increment paths remain.

**Behavior:** A normal collection can be recorded under `unknown`, while a mined item can be incremented on `blockMined` and again on `itemCollected`. `GetStatus` may later overwrite the optimistic total, causing goal completion and world state to oscillate.

**Impact:** Gather and craft goals can complete early or fail to recognize the actual item; inventory-based planning becomes non-deterministic. `[PR]` The `unknown` identity defect remains P1. The double-increment path is retained as a P2 design/correctness debt until a product decision or runtime reproduction establishes the intended authoritative event policy.

**Cheap checks:** Feed a representative metadata-array item entity through the adapter handler and assert a concrete item name. Apply one `BlockMinedEvent` followed by one matching `ItemCollectedEvent` and assert a single inventory increment.

**Task coverage:** `TSK-0366` covers the `unknown` identity bug and is Backlog. `TSK-0096` covers deduplication but is incorrectly marked Done against current source. Both need evidence comments; reconcile `TSK-0096` by reopening it or recording an explicit accepted-tradeoff decision.

### AUD-61-005 - Adapter reconnect backoff resets and terminal event handling is incomplete

**Evidence:** `MineflayerAdapter/index.js/connectBot` sets `_reconnectAttempts = 0` before every connection attempt, while the `end` handler computes backoff from that counter. `MineflayerAdapter/index.js` emits `blockMineSkipped` and `mineComplete`. `WebSocketBridge.ParseEvent` parses `mineComplete` but has no `blockMineSkipped` case. `AgentBackgroundService.ProcessEventsAsync` has no `MineCompleteEvent` case; it completes `MineBlock` on the first `BlockMinedEvent` instead. Unknown bridge events still fall through to `_ => null`.

**Behavior:** Sustained outages repeatedly retry at the base delay rather than increasing backoff. Hazard skip information is dropped. The adapter’s final mine count is not authoritative in the active runtime, so a multi-block mine can resolve its correlation after the first block and ignore the final `mined/targetCount` result.

**Impact:** Server hammering during outages, lost recovery context, premature action lifecycle transitions, and incorrect progress accounting. `[PR]` Reconnect backoff and premature mine completion remain P1. The dropped hazard-skip event is P2 unless runtime evidence shows it directly drives unsafe recovery decisions.

**Cheap checks:** Simulate two failed reconnects and inspect scheduled delays; send `blockMineSkipped` through the bridge and require a typed result; dispatch a count-three mine and assert the correlation remains active until `mineComplete`.

**Task coverage:** `TSK-0339` covers the reset backoff bug and is Backlog. `TSK-0396` covers missing adapter event parsing but is partially stale because `blockBelowChanged` and `mineComplete` now parse; it should be narrowed to the remaining `blockMineSkipped` parser. Active `MineCompleteEvent` consumption and terminal lifecycle semantics belong in `TSK-0413`/`TSK-0416`.

### AUD-61-006 - Boundary contracts permit invalid tool input and flatten external failures

**Evidence:** `Agent.Tools/Tools/CreatePageTool.cs/InputSchema` requires only `title`, while `ExecuteAsync` requires `body` or `content` after validation. `Agent.Memory/RestMemoryGateway.cs/GetPageAsync` returns null for every non-success status, and `GetPageTool` reports the result as not found. `Agent.Planning/Llm/OpenAICompatibleProvider.cs` and `AnthropicProvider.cs` return null for non-success responses without logging status or response body, unlike the more diagnostic Gemini path.

**Behavior:** A title-only request passes schema validation and fails later as an exception. A 401, 403, 404, or 500 memory response is indistinguishable to the caller. Provider authentication failures, rate limits, and outages collapse into the same null response.

**Impact:** Invalid LLM/tool calls become opaque failures, recovery cannot distinguish missing data from authorization or service failure, and production diagnosis loses the most useful boundary evidence. `[PR]` The dispatcher converts the later `CreatePage` exception into a failed `ToolResult`; this is a contract inconsistency and loss of failure identity, not an uncaught-exception claim. Severity is P2 for these individual defects.

**Cheap checks:** Validate a title-only `CreatePage` payload; use fake HTTP handlers returning 401 and 500 for `GetPageAsync`; and return provider 401 responses while asserting status/body diagnostics.

**Task coverage:** `TSK-0415` is Ready and is the appropriate boundary-contract owner. `TSK-0401` is Done but its current source and description still show the status-flattening behavior; add a regression comment and reconcile the Done state. `TSK-0417` separately covers repeated tool schema parsing.

### AUD-61-011 - Adapter command WebSocket is optionally authenticated and not explicitly network-scoped `[PR]`

**Evidence:** `MineflayerAdapter/index.js` creates `new WebSocketServer({ port: WS_PORT })`, defaults `WS_TOKEN` to null, and treats every connection as authenticated when the token is absent. The socket accepts movement, mining, placement, crafting, smelting, chat, creative provisioning, and query actions. `MinecraftAdapterConfig.AdapterSecret` also defaults to null and the host intentionally leaves `WS_TOKEN` unset in that mode.

**Behavior:** The adapter command plane can run in a trusted/no-auth mode while listening on the default port, without an explicit loopback-only bind or production fail-closed requirement. This is separate from REST API-key and SignalR controls. The configured-token path does reject pre-handshake commands and prevents a second authenticated connection, so the finding is about optional authentication and deployment boundaries, not an absence of handshake hardening.

**Impact:** A network client that can reach the adapter port may be able to issue high-impact Minecraft actions without passing the REST/LLM safety path. This is P1 for a network-reachable deployment and conditional P0 only if the socket is exposed to an untrusted network with no compensating controls.

**Cheap check:** Start the adapter without `WS_TOKEN`, connect from an integration client, and verify whether the client can connect implicitly and enqueue a movement or chat command. Repeat with an explicit loopback bind and with an invalid token.

**Task coverage:** `TSK-0264` provides partial handshake hardening but does not make authentication mandatory. `TSK-0408` and `TSK-0386` cover queue bounds/rate limiting, not identity or network binding. Create a focused security task for mandatory production authentication, explicit binding, and pre-auth command rejection.

## P2 Findings

`[PR]` The P2 set includes the lower-severity subfindings split from the P1 boundary findings: placeholder connect/stop route semantics, inventory double-counting, dropped hazard-skip telemetry, and flattened external failure identity.

### AUD-61-012 - Placeholder agent routes report state they do not establish `[PR]`

`POST /api/agent/connect` and `POST /api/agent/stop` return static success objects rather than invoking the corresponding runtime operations. The real `DELETE /api/agent/goal` path does mutate local cancellation state. This is a P2 control-surface contract defect distinct from the P1 emergency-stop delivery observability issue in `AUD-61-003`.

**Task coverage:** Create a focused task to remove or implement the placeholder routes, document the supported stop route, and make responses distinguish local cancellation from adapter acknowledgement.

### AUD-61-013 - Inventory double-counting policy is unresolved `[PR]`

`WorldStateProjector` applies inventory changes for both `BlockMinedEvent` and `ItemCollectedEvent`, and current comments/tests preserve that behavior. If both events describe one drop, the projected count can increment twice before a status refresh reconciles it. The event authority/idempotency policy needs an explicit product decision and regression test; the finding is P2 until runtime evidence shows unsafe early goal completion.

**Task coverage:** Reconcile `TSK-0096` against the current source, preserving `TSK-0366` for item identity extraction.

### AUD-61-014 - Adapter hazard-skip telemetry is dropped at the bridge `[PR]`

The adapter emits `blockMineSkipped`, but `WebSocketBridge.ParseEvent` has no typed case and unknown events fall through to `null`. This loses diagnostic context and may impede recovery analysis, but the audit found no direct unsafe transition caused by the missing event. Keep it P2 and narrow `TSK-0396` to this parser gap.

### AUD-61-015 - External boundary failures lose their typed identity `[PR]`

`GetPageAsync` returns null for every non-success response, and the OpenAI-compatible and Anthropic providers return null without retaining status diagnostics. `CreatePageTool` also accepts a title-only schema while execution requires content. The dispatcher turns ordinary tool exceptions into failed results, so the defect is opaque contract semantics rather than an assertion that tool exceptions necessarily escape. Keep this P2 under `TSK-0415`.

### AUD-61-007 - Runtime decomposition and dashboard publishing remain dead/dual architecture

`AgentRuntime` and the six manager interfaces are registered in `WebUI.Blazor/Program.cs`, but `AgentBackgroundService` still owns the active planning, dispatch, recovery, state, and dashboard paths. `RecoveryManagerImpl` returns false as a documented stub; `PlanningManagerImpl` and `ExecutionManagerImpl` are wrappers not used by the active loop; `DashboardPublisherImpl` reports `QueuedActions: 0` and is not called while the service has separate SignalR push helpers. This is architectural debt and an observability divergence risk, not a confirmed immediate outage.

**Task coverage:** `TSK-0369`, `TSK-0404`, `TSK-0412`, and `TSK-0413` cover the decomposition, dashboard, workflow, and lifecycle choices. Do not create a duplicate task; enrich the selected owner after council review.

### AUD-61-008 - `/api/about` still advertises stale runtime metadata

`WebUI.Blazor/Program.cs` returns `Version = "0.55.0"` and a Sprint 55 phase string, while startup derives the product version from assembly metadata and the roadmap identifies Sprint 59/60-era work. This is a user-visible diagnostic/documentation defect that can mislead operators and support triage.

**Task coverage:** `TSK-0373` remains Backlog and is the direct owner. `TSK-0288` is Done but does not make the endpoint dynamic.

### AUD-61-009 - Tool schemas are reparsed on every access

Most tool implementations return `JsonDocument.Parse(...).RootElement` directly from `InputSchema`; `ToolDispatcher.CallAsync` retrieves the schema on every call. A subset already caches the owning document, demonstrating inconsistent lifetime/performance patterns. The direct returned elements are also a fragile ownership convention even where current runtime behavior happens to work.

**Impact:** Repeated parsing/allocation in the hot dispatch path and inconsistent `JsonDocument` ownership semantics.

**Task coverage:** `TSK-0417` is Ready and directly covers caching. Keep this as a P2 performance/maintainability item, not a correctness claim without a reproducer.

### AUD-61-010 - Runtime regression coverage does not exercise the identified control-plane contracts

Current tests cover reconnect attempts and selected WebSocket parsing, but no focused test was found for asymmetric worker cancellation, `/api/agent/stop` behavior, SignalR authorization, MineComplete-driven lifecycle completion, or one-event-one-inventory semantics. The existing WebSocket tests do not make the historical “zero tests” claim valid, but the relevant acceptance scenarios remain absent.

**Task coverage:** `TSK-0416` and `TSK-0379` are the broad scenario/E2E owners. Add the concrete cases from AUD-61-001 through AUD-61-006 to their acceptance criteria rather than creating a separate test task unless the council recommends otherwise.

### AUD-61-016 - Adapter tests are not exposed through the package test script or CI `[PR]`

The checkout contains focused Node tests, including the `playerCollect` guard test, but `MineflayerAdapter/package.json` exposes `start`, `dev`, and `lint` only. The CI workflow runs `npm ci` and `npm run lint` for the adapter but does not run `node --test` or an equivalent package test command.

**Impact:** Adapter contract regressions can pass CI while C# tests remain green. This is a P2 QA/CI gap and should be fixed alongside, but not confused with, the runtime P1 findings.

**Cheap check:** Add a package-level test command, invoke it in CI, and deliberately break the metadata extraction test to verify the job fails.

**Task coverage:** No focused current task was found. Create a P2 task for exposing the adapter test command and wiring it into CI.

## Architecture and Scope Notes

- `AgentBackgroundService` remains the active runtime owner despite the registered manager graph. This audit treats the live service path as authoritative over comments and historical plans.
- `/api/*` API-key protection and antiforgery are distinct from SignalR authentication; `.DisableAntiforgery()` does not establish identity.
- Historical adapter findings were verified against current source. The old CommonJS-in-ESM `creativeProvider.js` issue is disproved: the checkout contains `creativeProvider.cjs` and uses `createRequire`.
- Historical claims that `mineComplete`, `actionCompleted`, and `blockBelowChanged` have no parser are stale or partially stale. The remaining gap is active consumption and the unparsed `blockMineSkipped` event.
- `[PR]` The adapter command WebSocket is a separate security boundary from REST and SignalR. Its configured-token path has partial hardening, but its null-token mode remains trusted and its bind/exposure contract is not fail-closed.
- No source implementation, task JSON, or base `MemorySmith` repository file was modified during discovery.

## Existing Task Reconciliation

| Finding | Existing task action |
|---|---|
| AUD-61-001 | Enrich TSK-0413 with worker supervision, sibling cancellation, shutdown, and reconnect acceptance criteria. |
| AUD-61-002 | Enrich TSK-0181; retain its security priority. |
| AUD-61-003 | Create focused task for endpoint semantics and observed emergency-stop delivery. |
| AUD-61-004 | Enrich TSK-0366; reconcile TSK-0096 as an unresolved P2 policy/implementation item. |
| AUD-61-005 | Enrich TSK-0339 and TSK-0396; put active lifecycle acceptance criteria in TSK-0413/TSK-0416. |
| AUD-61-006 | Enrich TSK-0415 and reconcile TSK-0401; retain TSK-0417 for schema caching. |
| AUD-61-007 | Enrich TSK-0369/TSK-0404/TSK-0412/TSK-0413; no duplicate task. |
| AUD-61-008 | Enrich TSK-0373. |
| AUD-61-009 | Enrich TSK-0417. |
| AUD-61-010 | Enrich TSK-0416/TSK-0379 with concrete scenarios. |
| AUD-61-011 | Create focused task for mandatory adapter authentication, explicit bind scope, and deployment fail-closed behavior. |
| AUD-61-012 | Create focused task for placeholder route semantics and truthful stop acknowledgement. |
| AUD-61-013 | Reconcile TSK-0096; keep TSK-0366 focused on item identity. |
| AUD-61-014 | Narrow TSK-0396 to the unparsed `blockMineSkipped` event. |
| AUD-61-015 | Enrich TSK-0415 with typed 401/403/404/429/500 and schema-validity criteria. |
| AUD-61-016 | Create focused P2 task for adapter `node:test` script and CI execution. |

## Peer Review Record

Four independent seats reviewed this report:

1. Architecture and Design
2. Runtime and Debugging
3. Safety and Security
4. Completeness and QA

1. Architecture and Design: accepted the findings with 92-99% confidence; split placeholder route semantics to P2 and assigned lifecycle ownership to `TSK-0413`.
2. Runtime and Debugging: accepted the worker, stop, inventory, and mine lifecycle findings with 93-98% confidence; split adapter lifecycle into P1 backoff/terminal behavior and P2 dropped skip telemetry.
3. Safety and Security: accepted SignalR and stop findings with 92-98% confidence; added `[PR]` `AUD-61-011` for the optionally authenticated adapter command WebSocket, conditional P0 only when externally exposed without compensating controls.
4. Completeness and QA: accepted the coverage and contract findings with 92-99% confidence; downgraded boundary diagnostics to P2, corrected stale test-coverage claims, and added `[PR]` `AUD-61-016` for missing adapter test/CI wiring.

**Consensus:** No unconditional P0 was confirmed. Blocking work is SignalR authorization, adapter command-socket authentication/binding, truthful emergency-stop delivery, worker supervision, inventory item identity, and authoritative mine terminal handling. Boundary typing, metadata, schema caching, dropped telemetry, and CI wiring are deferred P2 work but required for closure evidence.

**Explicit dissent:** The security seat rejected treating the adapter socket as telemetry-only because it accepts high-impact commands. The council also rejected a claim that every cancellation leaves the goal active: the real `DELETE /api/agent/goal` path mutates local state; the defect is the static stop route and unverified adapter delivery.

## Residual Risk and Assumptions

- This audit did not run the application against a live Minecraft server or MemorySmith instance. Runtime checks listed above are falsifiable acceptance checks, not claimed executions.
- The unauthenticated SignalR finding assumes the host is reachable beyond a trusted loopback-only deployment. Local-only deployments still benefit from an explicit authorization contract.
- The inventory double-count finding assumes both `blockMined` and `playerCollect` are emitted for the same collected drop, which is the normal Mineflayer path described by the current adapter comments and event wiring.
- Existing dirty worktree changes were preserved. Findings involving user-modified files should be rechecked against the final diff before implementation.