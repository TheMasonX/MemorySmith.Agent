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
