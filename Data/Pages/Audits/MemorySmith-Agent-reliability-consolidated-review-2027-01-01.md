# Reliability consolidation review

## Scope and conclusion

Reviewed [the reliability audit](msa-reliability-cleanup-audit-7e30da1.md), [audit 3](MemorySmith-Agent-audit-3-consolidation.md), and [round 2 synthesis](MemorySmith-Agent-synthesis-round-2.md) against `dev/round-3` at `7e30da1`. The existing TSK-0578–0585 cover most of the right work. The highest priority is a reliable path from request acceptance through observed completion, with bounded recovery and truthful chat. Keep the deterministic planner and existing tool safety boundaries.

The owner is comfortable removing personality and vision for now. Neither is needed for the core reliability work. Preserve text-based spatial queries, world observations and player-facing communication.

This is a code review and delivery recommendation. It does not establish that every reported symptom occurs in game.

## Verification

- `node --test test/*.js` in `MineflayerAdapter` passed 66/66.
- `dotnet test MemorySmith.Agent.Tests/MemorySmith.Agent.Tests.csproj --no-restore` built and ran 1,020 tests. One run passed 1,019 and failed `ActionQueue_IsDrained_AfterPlanIsCreated`. The isolated test passed, and a second full run with `--no-build --no-restore` passed 1,020/1,020. The first failure remains unexplained. Its 500 ms wall-clock cancellation and wait make timing sensitivity a plausible cause.
- No live Minecraft session was run. These results do not validate Survival, navigation or a real provider.
- Source traces below refer to the reviewed head. Recheck them when implementing.

## Findings and corrections

| Area | Evidence at the reviewed head | Assessment |
| --- | --- | --- |
| False promises | `AgentBackgroundService.HandleChatEventAsync` saves and records the model response before the switch, then enqueues it afterward. A null goal request only logs. `TryCreateGoalFromChatAsync` can enqueue an apology and return to the original reply. | Confirmed control flow. Gate both chat history and outgoing acknowledgments on acceptance. |
| Silent terminal states | The failed-goal branch and the planning exception handler clear `_currentGoal` after logging. | Confirmed in these branches. Publish terminal outcomes to the originating request. Preserve diagnostics for autonomous work without flooding chat. |
| Premature completion | `ActionFailedEvent` calls `CompleteCorrelatedActionById` or the tool-name variant. Both transition to `Completed`. | Confirmed. A failed action can appear successful. Fix the terminal state immediately. |
| Duplicate error paths | The adapter drain catch emits both `error` and `actionFailed`. `TryRouteAsError` uses tool-name matching and writes `_gameErrors`; the dispatch loop reads one message per cycle. The generic error mapping lacks a correlation ID. | Duplicate routing is confirmed. Misattribution to a later goal is plausible and needs a concurrent/queued regression test. |
| Timeouts and stale state | `SweepTimedOutActions` marks timeouts, but the shown sweep does not increment the goal failure budget. Two status timeouts clear `IsInventoryStale`. | Confirmed code paths. Stale data must stay stale until a fresh observation arrives. Test a silent adapter. |
| Progress and retries | Dispatch success can reset failure counters for progress-signal tools. The governor compares inventory totals, and recovery branches parse error text. | Confirmed mechanisms. The effect on each goal needs tests. Movement and equal-count crafting can be real progress. |
| Cancellation and partial plans | Consume, armor and shelter handlers call `CancelGoal`. Chained steps that fail parsing or creation can be omitted. | Confirmed. Distinguish interruption, replacement and explicit cancellation. Reject an invalid chain with the step index unless the player explicitly approves a partial plan. |
| Routing | `LlmChatInterpreter` consults the pattern fallback and contains truncated-JSON salvage. `IntentManager` and the service also map intents. | Confirmed multiple decision points. The claim that prompt wording causes roleplay remains a hypothesis. Test transcripts before attributing causality. |
| Existing infrastructure | `AgentBackgroundServiceTestHelper`, `MockWorldAdapter`, tool input schemas and dispatcher validation already exist. `AgentRuntime` and manager implementations are registered in DI. | Extend the test infrastructure. DI registration alone does not establish a working runtime owner. Verify production consumers before deleting. |

## Additional recommendations

### Give requests and actions separate identities

A request may contain many actions. Track the request ID, goal ID, action correlation ID and execution generation. Capture the requesting player and whether the work is autonomous. A terminal event belongs to its exact action and generation. Ignore or record stale results for diagnostics without letting them complete a newer goal. Test duplicate and out-of-order events, including a result arriving after stop or reconnect.

### Define completion at the right level

The adapter reporting that a command finished and a goal satisfying its world predicate are separate facts. Return typed outcomes with partial counts and observations when available. Verify inventory gains for gathering and smelting, and actual placed blocks for builds. A skipped placement is not a placed block. An action timeout means the outcome is unknown until reconciled. Do not blindly replay side-effecting actions.

Exactly-once delivery cannot be guaranteed across a broken connection. Make terminal handling idempotent, enforce one accepted terminal transition per action locally, and reconcile uncertain effects after reconnect. Use bounded deadlines appropriate to the action. Propagate cancellation to the adapter and test acknowledgment and cleanup.

### Keep the stop path independent

Stop must work while the model is slow, unavailable or parsing. Invalidate pending interpretation and queued work for the old generation so a late reply cannot start a cancelled goal. Pause/resume for short safety actions only when safe, and make explicit player replacement or cancellation authoritative. A disconnected adapter needs a visible unconfirmed-stop state until acknowledged.

### Bound recovery by observed change

Track attempts by goal, method, target and failure code. Reset budgets only on relevant observed progress. On repeated failure, choose a different safe method or finish with a reason. A waiting state needs a specific wake condition and deadline. Idle without an active goal is normal. Avoid periodic unsolicited chat about normal waiting.

### Reduce context carefully

Use compact, fresh vitals, current goal, last outcome and relevant nearby summaries by default. Offer on-demand spatial, inventory and memory queries for details. Include timestamps and unknown fields. Keep natural conversation available, while preventing unsupported action promises. A `say` response may answer a question, and an `act` response must pass capability and argument validation before an acknowledgment.

## Recommended delivery order

| Existing task | Suggested scope and exit evidence |
| --- | --- |
| TSK-0581 | Start with focused regression tests. Fix failed-action status and truthful acceptance/failure replies now. A small acceptance result can gate replies before the interpreter rewrite. Keep the original model response out of history until actually sent. Test interruption without losing the active goal. |
| TSK-0578 | Extend the existing service helper and mock adapter with scripted results, model responses, silence, disconnect and death. Exercise the full chat-to-outcome path. Replace timing sleeps with observable synchronization or a controlled clock. Run both suites in CI. |
| TSK-0580 | Centralize typed action outcomes. Keep domain observation events, remove their authority to independently mark unrelated actions complete. Test missing IDs, duplicates, late results and timeout reconciliation. Classify failures at their origin where possible. Remove text-based recovery decisions and tool-name fallback after migration. |
| TSK-0582 | Make one owner for active, paused and queued goals. Migrate move/follow, gather, craft/smelt, build and shelter incrementally. Include player priority, stop during interpretation, bounded retries and task-specific progress. Delete replaced state as each slice moves. |
| TSK-0579 | Generate the actionable capability list from registered tool schemas and an explicit request-to-goal mapping. Keep parsing separate from goal creation per AGENTS.md A-1. Reject malformed or incomplete commands. Preserve deterministic stop and safe status queries. Tell the player when interpretation is unavailable. |
| TSK-0584 | Remove unused personality and vision projects after checking references, solution/build configuration, tests and docs. Check any `#AgentProfile` consumers. Remove unused runtime DI and managers or migrate to them deliberately. Keep behavior tests when renaming sprint files. Separate data-table changes from deletion. |
| TSK-0585 | Reproduce the remaining hypotheses with focused tests. Record evidence for confirmed or rejected claims. Keep the prompt-roleplay hypothesis separate from confirmed routing defects. |
| TSK-0583 | Defer bounded model-selected recovery until deterministic methods and the runner are stable. Limit available tools, calls and time. Check each action against safety policy and verify completion in code. A model fallback cannot bypass a failed safety check. |

Avoid a broad feature freeze. Prioritize reliability over new campaign features while allowing small fixes needed for current player commands and safety. Revisit the survival work packages once the relevant runner and action gates pass. Keep existing work visible in the task board.

## Acceptance and release checks

1. Script unknown intent, invalid arguments, unavailable model, planner exception, repeated failure and silent adapter. Each accepted request reaches a terminal outcome or an explicit bounded wait. No false acknowledgment or orphaned work.
2. Exercise stop during interpretation, move, gather and build. Late events cannot revive the old request. Eat or shelter during a build and verify resumption or a clear reason why it cannot resume.
3. Test actual inventory and block changes, partial results, stale snapshots and reconnect. Verify no destructive retries after uncertain outcomes.
4. Run deterministic skill tests and live LAN trials for gather, craft, follow, build and shelter. Include unreachable targets and obstacles. Record seeds, outcomes, elapsed time and failure causes. Treat the audits' 9/10 targets as proposed gates and report sample sizes.
5. Investigate the observed test failure. Prefer event-based synchronization to raising timeouts. Preserve the behavior under test and run the suite repeatedly.

## Scope boundaries

The audit's proposed universal `say|act` response is a useful starting point. Clarifications, multi-step requests and observed answers need an explicit validated representation. Tool registration alone does not define all goal preconditions or permissions. Keep structured planning decisions and safety validation in the harness.

No code changes or live behavior fixes were made in this review. Existing task records were left unchanged.
