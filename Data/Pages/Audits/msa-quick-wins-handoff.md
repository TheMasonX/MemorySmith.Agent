# MSA quick-wins handoff

Source: [msa-bug-audit.md](./msa-bug-audit.md). Task keys are the MCP tasks created from it. Work them with the task-tracker workflow, and do not hand-edit `Data/Tasks`.

Each item is small and local, and fixes a real defect or a Rule E-3 violation. Items are ordered by ROI. Read the audit section for the full detail before you change code.

## Do these (in order)

1. **BUG-7 / SEC-4: denied-command bypass.** Task TSK-0477.
   `DefaultDeniedCommands` in `WebUI.Blazor/AgentBackgroundService.cs` (~470–486) is an exact match on the first token. Split on any whitespace, not just the space character. Normalise aliases before the check (`/tp`, `/give`, `/clear`, `/xp`, `/effect`, `/data`, `/enchant`, `/attribute`, `/item`). Add tests for a tab, a double space, and an alias.

2. **WS-1 / BUG-1: reconnect budget.** Task TSK-0473.
   In `Agent.World.Minecraft/WebSocketBridge.cs` (~180–252), reset `attempt` after a successful reconnect. Observe the fire-and-forget task, so a final failure logs at Error (Rule E-3). Test with a fake socket.

3. **PLAN-1: overflow in command parsing.** Task TSK-0479.
   In `Agent.Planning/IntentManager.cs` (~122–201), replace `int.Parse` with `int.TryParse` and log a skip. Replace the `\d{9,}` magic number in `ChatConstruction.cs` (~37) with a named constant. Test with `gather 3000000000 oak_log`.

4. **LLM-1: truncated JSON skips the clarification gate.** Task TSK-0476.
   In `Agent.Planning/LlmChatInterpreter.cs` `TryParseTruncatedJson`, read `confidence` and `clarificationQuestion` with the existing helpers, rather than hard-coding 1.0. Add a test with a truncated, low-confidence decision.

5. **LLM-3: one bad field discards the whole decision.** Task TSK-0476.
   In `LlmChatInterpreter.GetInt`, use `TryGetInt32` per field instead of `GetInt32()`.

6. **PROJ-1: silent event drops.** Task TSK-0482.
   `Agent.Core/WorldStateProjector.cs` `StoreFacts` (~234–417) has no `default`. Add one that logs at Debug with the type name. List the intentionally ignored types explicitly (see the audit list). Remove the orphaned TSK-0117 comment at ~415.

7. **WM-1: dead `block` lookup in PlaceBlock.** Task TSK-0483.
   In `Agent.Core/Models/WorldModel.cs` `PredictPlace`, use a nullable lookup so the `block` fallback works. First confirm the argument name the dispatcher sends.

8. **TM-2: `required` skipped when there are no `properties`.** Task TSK-0489.
   In `Agent.Tools/ToolDispatcher.cs` `ValidateAgainstSchema` (~277–291), check `required` before the early `null` return.

9. **TM-3: silent catch.** Task TSK-0489.
   In `SearchMemoryTool.cs` (~58–60), log the caught exception at Warning.

10. **BUG-12: wrong archive extension.** Task TSK-0487.
    Archived LLM logs are gzip files named `.zip`. Rename the extension to match the format, and update any reader.

11. **WIKI-2 / WM-3: inline literals.** Tasks TSK-0484 and TSK-0475.
    Move the `SessionFacts.cs` regex bounds and 100 ms timeout (~18–19) to named constants. Name the `WorldModel` literals, and clamp food at zero.

## Optional, if time allows

- **WS-4: position fields default to 0** (task TSK-0475). Use a nullable `GetIntOrNull` for position fields so a missing coordinate is not read as the origin.
- **PLAN-8: placeholder `_ => false` predicate** (task TSK-0481). Mark it or replace it.

## Do not start these yet

These need a verify step first, or are bigger than a quick win:
- BUG-4, BUG-10, LLM-6, MSR-1, EV-1, SEC-2, SEC-5, WH-2 (verify reachability or intent first).
- Refactors: DUP-*, ARCH-*, MGR-*, planner unification (TSK-0480).
- Overlaps with existing tasks TSK-0396 and TSK-0436. Check them before the bridge and adapter items.

## Validation for every item

- Add a focused NUnit test that fails before the fix, where feasible.
- `dotnet build` with `TreatWarningsAsErrors`. Run the targeted tests with `dotnet test --filter`.
- Follow AGENTS.md: Rule E-3 logging, no magic numbers, `using` before the file-scoped namespace.
- Update the task with evidence (file paths and test results) before setting it to Done.

## Notes

- The audit was read-only, so none of these fixes has been run yet. The line numbers come from the audit doc and may have moved.
- The harness MCP client for MemorySmith.Agent failed to initialise during the task synthesis. If it still fails, use the same JSON-RPC route with the `X-Api-Key` from `.vscode/mcp.json`.
