# Pending task updates

The MCP task server was unreachable when v0.61.0 was finished. Apply these with the
`memorysmith_task_*` tools once it is back, then delete this file.

## Mark Done

Evidence for all: `dotnet test` 868/868, `node --test` 13/13, eslint clean,
`Test-TaskRecords.ps1` passed, dashboard checked in headless Edge.

| Task | Delivered in |
|------|--------------|
| TSK-0470 | `WebUI.Blazor/AgentBackgroundService.cs` (entity/status log levels) |
| TSK-0471 | `WebUI.Blazor/wwwroot/index.html`, `Dtos.cs` (live panels, current action, escaping). Also fixed two dashboard-only-mode crashes in `Program.cs` (antiforgery registration, `[FromServices]`) |
| TSK-0472 | `LiveLogBuffer.cs`, `Program.cs`, `index.html` (search, exceptions, scroll, counts) |
| TSK-0418 | `Agent.World.Minecraft/MinecraftAdapter.cs` (`ILogger` instead of `Debug.WriteLine`) |
| TSK-0436 | `MinecraftAdapter.cs` (disconnect logging, no SIGTERM wait on Windows) |
| TSK-0396 | `WebSocketBridge.cs`, `Agent.Core/Events/WorldEvents.cs` |
| TSK-0035 | `MineflayerAdapter/craftDiagnostics.js`, `index.js` |
| TSK-0373 | `Program.cs` `/api/about`, `Directory.Build.props`. Verified with a live request; no automated endpoint test added |

## Check, then close as already implemented

- TSK-0019: plan run-length grouping.
- TSK-0048: `LiveLogBuffer` and its sink.
- TSK-0385: duplicate hostile context.

## Comment

- TSK-0170: partially addressed by the v0.61.0 logging and dashboard changes.

## v0.63.0

Evidence: `dotnet test` 895/895, `node --test` 14/14, eslint clean. Respawn not yet tried in game.

| Task | Update |
|------|--------|
| TSK-0192 | Done: `MineflayerAdapter/spawnWatch.js`, `index.js` |
| TSK-0211 | Archive: duplicate of TSK-0192 |
| TSK-0384 | Done: `Agent.Planning/Goals/BuildGoal.cs` |
| TSK-0407 | Archive: duplicate of TSK-0384 |
| TSK-0423 | Comment: id added; concurrent builds of one blueprint may still share fact keys |

Check, then close as already implemented: TSK-0180 (Gemini key is sent in a header), TSK-0370 and
TSK-0400 (duplicates; every provider reads `LlmMaxResponseTokens`).

## TSK-0469 (v0.62.0, Minecraft Wiki lookup)

Set to InProgress; mark Done after one question has been answered in game.

- Implemented: `Agent.Memory/MinecraftWikiClient.cs`, `WikiText.cs`, `WikiOptions.cs`,
  `Agent.Tools/Tools/SearchWikiTool.cs`, `lookup` intent in `Agent.Planning/LlmChatInterpreter.cs`,
  `Agent:Wiki` config.
- Evidence: `dotnet test` 875/875, `Test-TaskRecords.ps1` passed, article fetch and conversion
  checked against minecraft.wiki.
- DeepSeek (`deepseek-chat`) check: answered a common question directly, chose `lookup` for copper
  golem and potion of infestation, and left a gather command alone. Not yet tried in game.
- Source is `minecraft.wiki`; the task's `minecraftwiki.net` link redirects to the old Fandom wiki.

## New task: web UI command center and agent MCP server (v0.64.0)

Create as High, labels `domain:webui`, `type:feature`, then mark Done.

- Implemented: `WebUI.Blazor/Logging/ActivityLog.cs`, `Agent.Planning/Llm/RecordingLlmProvider.cs`,
  `WebUI.Blazor/AgentViews.cs`, `AgentMcpTools.cs`, dashboard Activity and Help tabs (`activity.js`).
- Evidence: `dotnet test` 900/900; live run with a stand-in adapter recorded chat, a DeepSeek call,
  tool calls and results; REST, MCP and both tabs checked. Not yet tried in game.

## New task: safe shutdown and redeploy script (v0.65.0)

Create as High, labels `domain:webui`, `type:feature`, then mark Done.

- Implemented: `WebUI.Blazor/AgentShutdown.cs`, `POST /api/agent/shutdown`, `shutdown_agent` MCP tool,
  dashboard Shut down button, adapter `shutdown` action and reconnect backoff fix,
  `Scripts/Deploy-Agent.ps1`.
- Evidence: see the v0.65.0 commit. Not yet tried with the bot in a world.

## New task: bounded inventory snapshot coalescing

Create as Medium, labels `domain:adapter`, `type:bug`.
- Changelog: continuous slot updates no longer postpone inventory snapshots indefinitely; publish at most once per 100 ms window by default.
- Files: `MineflayerAdapter/inventorySync.js`, `MineflayerAdapter/test/inventorySync.test.js`.
- Local isolated Node 22.16.0 validation: regression fails on original (0 instead of 2 publications), passes after fix; existing test also passes (2/2). Full adapter suite, lint and live Minecraft validation pending.

## New task: crafting diagnostic metadata fidelity

Create as Low, labels `domain:adapter`, `type:bug`.
- Changelog: crafting shortfalls now use the same metadata filter as Mineflayer recipesFor.
- Files: `MineflayerAdapter/craftDiagnostics.js`, `MineflayerAdapter/test/craftDiagnostics.test.js`.
- Evidence: inspected locked Mineflayer 4.37.1 craft.js and prismarine-recipe 1.5.0 recipe.js. Delta entries already aggregate by ID and metadata; do not collapse variants by ID. Table availability is handled separately by the craft action.
- Isolated Node 22.16.0 tests: original 2/4, fixed 4/4; syntax check passed. Full suite, lint and live game validation pending (npm DNS unavailable).
