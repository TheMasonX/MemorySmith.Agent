# Live companion checks

Use the current Minecraft 1.16.5 Open to LAN port in place of 51277. Start Leo with `Scripts/Start-Agent.ps1 -Port 51277`. Run each probe separately from the repository root. All use localhost and a real second player named LanTester. Keep Leo in view of the tester spawn. Chat is public and instructions affect the live world.

~~~powershell
node MineflayerAdapter/lan-probe.mjs 51277 "Leo, what can you see?" "Leo, status"
node MineflayerAdapter/follow-probe.mjs 51277
node MineflayerAdapter/interrupt-probe.mjs 51277
~~~

The chat probe prints replies and positions. Follow moves the tester. Interrupt requires a clear route 36 blocks east of Leo and checks stopping, accepting a new destination and identifying the block under the original position. Use creative mode on a safe test map.

## Obstacle course

This fixture assumes a flat floor at Y=3 across X=96..109 and Z=112..120. Inspect the site first. Setup and cleanup log in as Leo and require creative mode and commands. They change 33 cells. Never run them against an existing build. Cleanup requires the complete fixture and only replaces cyan wool. If interrupted during setup, inspect for partial changes before proceeding.

1. Stop the agent and run `node MineflayerAdapter/course-probe.mjs 51277 setup`.
2. Start the agent and run `node MineflayerAdapter/course-probe.mjs 51277 run`. Check the recorded positions, destination and barrier assertions.
3. Stop the agent and run `node MineflayerAdapter/course-probe.mjs 51277 cleanup`. It checks each resulting cell for air. Restart the agent.

## Isolated survival build and gathering

Use only on the local flat test map. This changes Leo's inventory through normal harvesting, crafting and placement. The fixture occupies X=102..114, Y=27..32, Z=112..120. It requires an empty volume, creative Leo, permission to fill blocks and teleport himself, plus a clear return position at 108 4 116. Keep players away until cleanup.

1. With the agent stopped run `node MineflayerAdapter/survival-fixture.mjs 51277 setup`. It builds a lit platform with glass walls and a three-log birch trunk.
2. Start the agent. Use the chat probe to request `Leo, run /gamemode survival @s` and confirm the mode. Check inventory. Ask Leo to gather birch logs targeting his current total plus three. Ask for inventory during gathering and confirm a prompt reply, then the final total.
3. With at least five oak logs available, request `Leo, build a bridge at 105 28 117`. Wait for completion. Request `Leo, build an arch at 105 28 115`. During either job ask for status.
4. Run `node MineflayerAdapter/survival-fixture.mjs 51277 verify` to check every cell, including air. Use `inspect` to diagnose incomplete work.
5. Restore Leo with `Leo, run /gamemode creative @s`. Confirm mode and stop the agent. Run `node MineflayerAdapter/survival-fixture.mjs 51277 cleanup` to return Leo to ground and remove the fixture and test builds. Check with `inspect` before restarting the agent.

For the creative variant, leave the tree intact. Place an emerald block at 112 28 118 and a gold block at 112 28 117. Build the arch and bridge at the same coordinates as above. Use `Leo, verify the last build` after each one. The bot checks planned block types in the current or most recently completed blueprint for this session. This excludes orientation and unplanned spaces. Append `creative` to both the fixture verify and cleanup commands to include the additional cells.
