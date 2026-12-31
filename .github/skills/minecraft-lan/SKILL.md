---
name: minecraft-lan
description: "Drive Leo in a local Minecraft LAN world, observe replies and movement, and verify MemorySmith.Agent behavior with repeatable Mineflayer probes. Use for live companion, navigation, awareness and survival tests."
argument-hint: "LAN port, feature to test, and test world or location"
user-invocable: true
disable-model-invocation: false
---

# Minecraft LAN testing

Use this skill when testing the agent through real Minecraft chat. Run commands from the repository root. See [LAN test reference](../../../MineflayerAdapter/LAN-TESTS.md) for fixture details.

## Connect

1. Identify the current Open to LAN port from the game or the user. Ports can change after reopening LAN. Use 1.16.5 for the established test workflow.
2. Check whether Leo is connected and whether the host is already running. Start the host only if needed with `Scripts/Start-Agent.ps1 -Port PORT`. This runs in the foreground. Keep its session and logs available.
3. Check Node dependencies in MineflayerAdapter and .NET build status. Use the existing environment configuration for DeepSeek. Never print API keys or credentials.
4. Use a second client to send chat. Replace PORT with the actual number. Keep Leo within the observer's loaded range.

## Select a probe

- Chat and awareness `node MineflayerAdapter/lan-probe.mjs PORT "Leo, what can you see?" "Leo, status"`
- Memory `node MineflayerAdapter/lan-probe.mjs PORT "Leo, what is the LAN test marker?"` requires a previously saved marker. For a new test use an explicit remember request, then recall it after restarting the host.
- Following `node MineflayerAdapter/follow-probe.mjs PORT` moves the tester and checks follow and stop.
- Interruption `node MineflayerAdapter/interrupt-probe.mjs PORT` needs a clear route 36 blocks east and checks stop, recovery and block inspection.
- Course `node MineflayerAdapter/course-probe.mjs PORT run` requires the fixture described in LAN-TESTS.md. Setup and cleanup require Leo offline and creative commands.
- Survival fixture `node MineflayerAdapter/survival-fixture.mjs PORT inspect` observes the fixed test area. Read the script before using setup, verify or cleanup. These modes have different preconditions and some modify the world.

## Work safely

Inspect terrain, players, inventory and nearby threats before movement or building. Prefer a disposable world for destructive tests. Do not run multiple probes using the same username simultaneously. Setup and cleanup can alter blocks and player position. Inspect exact coordinates and preconditions before executing them. Stop the agent before logging in as Leo for fixture changes. Never overwrite existing structures. If a fixture is partially applied, inspect it before cleanup.

## Diagnose and verify

Read the host and adapter logs for action dispatch, completion and failures. Compare the observer's positions and actual block states with chat replies. Acknowledgement alone does not establish completion. For survival, verify inventory changes and the final blocks. Record mode, coordinates, observed results and limitations in the wiki task using the task-tracker skill. Keep secrets out of logs and commits.

Run `dotnet test MemorySmith.Agent.slnx --no-restore` and, from MineflayerAdapter, `node --test` and `npm run lint` after code changes. Stop only host sessions you started. Leave the user's game running. Commit relevant changes locally when requested and never push without authorization.
