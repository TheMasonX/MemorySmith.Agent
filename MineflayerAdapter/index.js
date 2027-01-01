import { gotoOrEscape, walkable, navigatePlayer, verifiedGoto } from './playerNavigation.js';
import { consumeFood, edibleFood, gearUp, equipmentSummary } from './survivalEquipment.js';
import { shelterActivity } from './shelterActivity.js';
/**
 * MineflayerAdapter — Node.js bridge between the MemorySmith.Agent C# host
 * and a Minecraft server.
 *
 * Sprint 2a: craft case now pathfinds to the nearest crafting table before
 *   calling bot.craft() for recipes that require one.
 *
 * Phase 5b additions:
 *   - chat event: includes playerX/Y/Z.
 *
 * Sprint 9 (flat-area scanner):
 *   - A1: vertical scan window widened.
 *   - A2: compactness scoring added.
 *   - A5: slope/roughness penalty.
 *
 * Sprint 18 (house-building MVP):
 *   - toVec3(x,y,z): helper that creates a position object with .floored() so
 *     bot.blockAt() doesn't crash. Mineflayer now calls pos.floored() internally;
 *     plain {x,y,z} objects no longer work. All blockAt calls in findFlatArea updated.
 *   - Emergency stop: handleStop() clears cmdQueue, stops pathfinder, sets _stopRequested.
 *     The "stop" action bypasses the command queue and executes immediately in the ws
 *     message handler — so "leo stop" now truly stops in-progress mining/pathfinding.
 *   - Mine/wander/findFlatArea check _stopRequested at the start of each iteration.
 *
 * Sprint 25 (action correlation):
 *   - correlationId: extracted from incoming action message and echoed in all result
 *     events. Enables C#-side end-to-end action lifecycle tracking.
 */

import { createCompanion } from './companion.js';
import { describeMissingRecipe } from './craftDiagnostics.js';
import { craftMissingPrerequisites, waitForInventoryGain } from './craftPrerequisites.js';
import { overheadHazard, selectHarvestTarget, diagnoseMissingHarvest, harvestBatch, waitForPickup, acceptableBlockIds, scanHarvestCandidates, explicitTargetRefusal } from './harvestTargets.js';
import { supplyCreativeBlock } from './creativeSupply.js';
import { collectSupplies } from './collectSupplies.js';
import { canHarvest } from './harvestPolicy.js';
import { nightObservations, seekShelter, digRefuge, safeDescent, refugePlan, repairRefuge } from './nightWatch.js';
import { enterNearbyRoom } from './rooms.js';
import { restoreReceipt } from './shelterReceipt.js';
import { rememberExit, leaveShelter, forgetExit } from './shelterExit.js';
import { defendInReach, retreatSites } from './defense.js';
import { watchInventory } from './inventorySync.js';
import { watchSpawns } from './spawnWatch.js';
import mineflayer from 'mineflayer';
import mflPathfinder from 'mineflayer-pathfinder';
const { pathfinder, goals: pfGoals } = mflPathfinder;
import { WebSocketServer } from 'ws';
import { emitGameModeEvent, normalizeGameMode } from './gameModeState.js';
import { logIds, findTable, placeTable } from './craftingStation.js';
import { toVec3 } from './vec3.js';
// Sprint 52 modularization (TSK-0166): extracted to separate modules.
import * as C from './config.js';
// ESM shim: re-enable require() for CommonJS modules and package metadata.
import { createRequire } from 'module';
const require = createRequire(import.meta.url);
// logger.js was renamed to logger.cjs (TSK-0391) to fix the cross-format
// import error when creativeProvider.cjs requires it. Use createRequire
// for the CommonJS import.
const { logStructured } = require('./logger.cjs');
import { createMovements } from './movements.js';

// ── Environment / connection ──────────────────────────────────────────────────

const WS_PORT  = parseInt(process.env.WS_PORT   ?? '3000',  10);
const MC_HOST  = process.env.MC_HOST   ?? 'localhost';
const MC_PORT  = parseInt(process.env.MC_PORT   ?? '25565', 10);
const MC_USER  = process.env.MC_USERNAME ?? 'Leo';
const MC_VER   = process.env.MC_VERSION;
const WS_TOKEN = process.env.WS_TOKEN ?? null;
const PLACEMENT_VERIFY_ATTEMPTS = 3;
const PLACEMENT_VERIFY_DELAY_MS = 100;

// ── Tunable constants ─────────────────────────────────────────────────────────
// Sprint 52 modularization: all constants live in ./config.js.
// Imported as `C` at the top of this file — reference as C.CONSTANT_NAME.
// See config.js for full documentation of each constant.

// ── Sprint 56 (TSK-0263): Reconnect constants ──────────────────────────────────
const RECONNECT_BASE_DELAY_MS = 2000;   // initial delay before first reconnect
const SHUTDOWN_FLUSH_MS = 250;          // time for the quit packet to leave before exiting
const RECONNECT_MAX_DELAY_MS   = 60000; // max backoff (1 minute)
const RECONNECT_BACKOFF_FACTOR = 2;     // exponential multiplier
const AUTO_EAT_HEALTH_THRESHOLD = 10;   // half-hearts — eat automatically at or below this HP
const AUTO_EAT_COOLDOWN_MS = 5000;      // minimum gap between automatic eat attempts
const MAX_FOOD_LEVEL = 20;              // Minecraft hunger bar maximum

// ── Sprint 19: Structured file logging ────────────────────────────────────────
// Sprint 52 modularization: logStructured() lives in ./logger.js.
// See logger.js for the full implementation.

// ── Sprint 18: Emergency stop state ───────────────────────────────────────────
// Set by handleStop(), cleared at the start of each action case.
// Checked inside long-running loops (mine while, findFlatArea column scan) to
// allow the C# "stop" command to abort in-progress actions immediately.

let companion;
let _stopRequested = false;
/** Last-known world position per player username; survives entity untracking. */
const _lastPlayerPos = new Map();
// Positions ("x,y,z") of blocks this bot placed and verified this session.
// findFlatArea skips columns containing them so it never reuses its own builds.
const _botPlacedKeys = new Set();

// Sprint 57: Track the action type currently being dispatched so handleStop()
// can avoid cancelling pathfinder navigation during place/move actions.
// Set before dispatch() call in drainQueue; cleared after dispatch completes.
// Values: null (none), 'place', 'move', 'mine', 'wander', etc.
let _dispatchingAction = null;

/**
 * Immediately aborts the current operation:
 *   1. Sets _stopRequested so in-progress loops exit on next iteration.
 *   2. Clears cmdQueue so no more queued commands run.
 *   3. Calls bot.pathfinder.setGoal(null) to cancel active pathfinding —
 *      when interrupted by a player or by damage. Routine cleanup lets
 *      move/place finish to avoid abandoning a pending placement.
 * Bypasses the queue so an active goto cannot block cancellation.
 */
function handleStop(interruptNavigation) {
  companion?.stop();
  _stopRequested = true;
  cmdQueue.length = 0;
  const isNavigatingAction = _dispatchingAction === 'place' || _dispatchingAction === 'move';
  if (interruptNavigation || !isNavigatingAction) {
    try { bot.pathfinder.setGoal(null); }
    catch (err) { console.debug('[stop] setGoal cancel ignored (bot may not be connected):', err && err.message); }
  } else {
    console.log('[stop] suppressing pathfinder cancel — active', _dispatchingAction, 'navigation in progress');
  }

  sendEvent('stopComplete', {});
  console.log('[stop] done');
}


const wss = new WebSocketServer({ port: WS_PORT });
let agentSocket = null;
let spawnPos = null;

/**
 * Sends a structured event to the C# host over the WebSocket connection.
 * Wrapped in try/catch (TSK-0387) so that ERR_STREAM_DESTROYED or other
 * WebSocket send failures don't crash the Node.js process.
 */
function sendEvent(event, data = {}) {
  if (agentSocket?.readyState !== 1 /* OPEN */) return;
  try {
    agentSocket.send(JSON.stringify({ event, ...data }));
  } catch (err) {
    logStructured('error', 'ws', 'sendEvent failed', {
      event,
      error: err.message,
      readyState: agentSocket?.readyState,
    });
  }
}

async function verifyPlacement(targetPos, material) {
  for (let attempt = 0; attempt < PLACEMENT_VERIFY_ATTEMPTS; attempt++) {
    const observed = bot.blockAt(targetPos);
    if (observed?.name === material) return observed;
    if (attempt < PLACEMENT_VERIFY_ATTEMPTS - 1) {
      await new Promise(resolve => setTimeout(resolve, PLACEMENT_VERIFY_DELAY_MS));
    }
  }
  return bot.blockAt(targetPos);
}

// ── Sequential command queue ─────────────────────────────────────────────────

const cmdQueue = [];
let dispatching = false;

function enqueueCommand(msg) {
  cmdQueue.push(msg);
  if (!dispatching) drainQueue();
}

async function drainQueue() {
  dispatching = true;
  while (cmdQueue.length > 0) {
    const msg = cmdQueue.shift();
    // A stop drains every queued action. Anything dequeued subsequently is
    // new work, including craft and smelt as the first action of a new goal.
    _stopRequested = false;
    _dispatchingAction = msg.action; // Sprint 57: track for handleStop suppression
    await dispatch(msg).catch(e => {
      if (_stopRequested && e.name === 'GoalChanged') return;
      // Sprint 41: include action args (position, block, etc.) in the error event
      // so C# can log the exact context of the failure, not just the error message.
      const errorData = { action: msg.action, message: e.message };
      if (msg.arguments) {
        if (msg.arguments.x != null) errorData.x = msg.arguments.x;
        if (msg.arguments.y != null) errorData.y = msg.arguments.y;
        if (msg.arguments.z != null) errorData.z = msg.arguments.z;
        if (msg.arguments.block)   errorData.block = msg.arguments.block;
        if (msg.arguments.material) errorData.material = msg.arguments.material;
        if (msg.arguments.item)    errorData.item = msg.arguments.item;
      }
      console.error(`[dispatch] ${msg.action} failed at`, errorData);
      sendEvent('error', errorData);
      // TSK-0165: emit actionFailed with machine-readable reason code
      // so C# can correlate the failure to a specific dispatched action.
      const reasonCode = classifyError(e.message, msg.action);
      sendEvent('actionFailed', {
        action: msg.action,
        reasonCode,
        message: e.message,
        correlationId: msg.correlationId,
        timestamp: new Date().toISOString(),
      });
    });
    _dispatchingAction = null; // Sprint 57: clear after dispatch completes
  }
  dispatching = false;
  _dispatchingAction = null; // Sprint 57: safety clear on drain exit
}

// ── TSK-0165: Error classification for machine-readable reason codes ─────────

/**
 * Classifies an error message into a machine-readable reason code.
 * Used by actionFailed events so the C# evaluator can make structured
 * decisions instead of parsing free-form error strings.
 */
function classifyError(message, action) {
  const m = (message ?? '').toLowerCase();
  if (m.includes('no') && (m.includes('path') || m.includes('route')))
    return 'path_no_path';
  if (m.includes('timeout') || m.includes('timed out'))
    return 'path_timeout';
  if (m.includes('blocked') || m.includes('obstructed'))
    return 'path_blocked';
  if ((m.includes('no') || m.includes('not found')) && (m.includes('block') || m.includes('within')))
    return 'no_block_found';
  if (m.includes('not in inventory') || m.includes('missing') || m.includes('not found') && m.includes('item'))
    return 'missing_item';
  if (m.includes('recipe') && (m.includes('missing') || m.includes('not found')))
    return 'missing_recipe';
  if (m.includes('dig') && m.includes('fail'))
    return 'dig_failed';
  if (m.includes('not spawned') || m.includes('not connected'))
    return 'not_spawned';
  if (m.includes('furnace') && (m.includes('not found') || m.includes('no')))
    return 'furnace_not_found';
  if (m.includes('crafting') && m.includes('table'))
    return 'crafting_table_not_found';
  return 'unknown_error';
}

// ── WebSocket connection handling ────────────────────────────────────────────

wss.on('listening', () => console.log(`[ws] listening on port ${WS_PORT}`));

// Sprint 32 SEC-02: connection-level authentication state.
// When WS_TOKEN is set, the first message from each connection must be a
// handshake message: {"type":"handshake","secret":"<WS_TOKEN>"}.
// Commands arriving before a successful handshake are rejected and the
// connection is closed. When WS_TOKEN is null, all connections are trusted
// (dev/localhost mode). The secret value is never logged.

wss.on('connection', (ws) => {
  // Sprint 56 (TSK-0264): Don't assign agentSocket until authenticated.
  // Previously agentSocket = ws was set immediately on TCP connection,
  // allowing unauthenticated clients to receive broadcast events and
  // silently replacing the legitimate C# host.

  // Track per-connection auth state. No secret configured → pre-authenticated.
  let isAuthenticated = !WS_TOKEN;

  // Dev mode: no token → assign immediately (but reject second connection).
  if (isAuthenticated) {
    if (agentSocket?.readyState === 1) {
      console.warn('[ws] second connection rejected — already connected (dev mode)');
      ws.close(1008, 'Already connected');
      return;
    }
    agentSocket = ws;
    console.log('[ws] C# agent connected (dev mode, no auth)');
  }

  ws.on('message', (raw) => {
    let msg;
    try { msg = JSON.parse(raw.toString()); }
    catch (e) { console.error('[ws] bad JSON:', e.message); return; }

    // Sprint 32 SEC-02: handle handshake message type first.
    if (msg.type === 'handshake') {
      if (WS_TOKEN && msg.secret !== WS_TOKEN) {
        console.warn('[ws] handshake rejected: invalid secret');
        ws.close(1008, 'Unauthorized');
        return;
      }
      // Sprint 56 (TSK-0264): Reject second connection when already authenticated.
      if (agentSocket?.readyState === 1) {
        console.warn('[ws] second connection rejected — already connected');
        ws.close(1008, 'Already connected');
        return;
      }
      isAuthenticated = true;
      agentSocket = ws;
      console.log('[ws] handshake accepted');
      if (bot?.entity) {
        sendBotStatus();
        emitGameModeEvent(bot, sendEvent, logStructured);
      }
      return;
    }

    // Reject any command arriving before a successful handshake.
    if (!isAuthenticated) {
      console.warn('[ws] command rejected: not authenticated (missing handshake)');
      ws.close(1008, 'Unauthorized');
      return;
    }

    // Sprint 18: emergency stop bypasses the command queue — execute immediately.
    // This ensures "leo stop" actually stops in-progress mining/pathfinding
    // rather than being queued behind the current action.
    if (msg.action === 'stop' || msg.action === 'StopNow' || msg.action === 'EmergencyStop') {
      handleStop(msg.arguments?.interruptNavigation === true);
      return;
    }

    if (msg.action === 'shutdown') {
      handleStop(true);
      shutdown();
      return;
    }

    // Observations and ordinary replies can run during long actions.
    // Slash commands must remain serialized with other world changes.
    if (msg.action === 'status' || msg.action === 'queryBlocks' || msg.action === 'queryEntities' || msg.action === 'scanBlocks' || msg.action === 'scanArea' ||
        (msg.action === 'chat' && typeof msg.arguments?.message === 'string' &&
          !msg.arguments.message.trimStart().startsWith('/'))) {
      dispatch(msg).catch(error => sendEvent('actionFailed', {
        action: msg.action, message: error.message, correlationId: msg.correlationId
      }));
      return;
    }
    enqueueCommand(msg);
  });

  ws.on('close', () => {
    if (agentSocket === ws) agentSocket = null;
    console.log('[ws] C# agent disconnected');
  });

  ws.on('error', (e) => console.error('[ws] socket error:', e.message));
});

// ── Mineflayer bot ────────────────────────────────────────────────────────────

const botOpts = {
  host: MC_HOST,
  port: MC_PORT,
  username: MC_USER,
  hideErrors: true, // the 'error' handler logs them; the library would also dump each stack
  ...(MC_VER ? { version: MC_VER } : {}),
};

console.log(`[mc] connecting to ${MC_HOST}:${MC_PORT} as ${MC_USER}`);

// ── Sprint 56 (TSK-0263): Reconnect-capable bot creation ──────────────────────
// Wrapped so reconnect (after disconnect/kick) can re-create the bot and
// re-register all event handlers without restarting the process.

let bot;
let _reconnectAttempts = 0;
let _reconnectTimer = null;
let _shuttingDown = false;

function connectBot() {
  bot = mineflayer.createBot(botOpts);
  bot.loadPlugin(pathfinder);
  registerBotEventHandlers();
  return bot;
}

function registerBotEventHandlers() {
  // ── Bot event forwarding ──────────────────────────────────────────────────

  watchSpawns(bot, () => {
    if (_reconnectAttempts > 0) {
      console.log('[mc] reconnected successfully');
      logStructured('info', 'reconnect', 'reconnected', { attempt: _reconnectAttempts });
      sendEvent('reconnected', { attempt: _reconnectAttempts, timestamp: new Date().toISOString() });
      _reconnectAttempts = 0; // only a successful join restarts the backoff
    }
    restoreReceipt(bot, rememberExit);
    spawnPos = { x: bot.entity.position.x, y: bot.entity.position.y, z: bot.entity.position.z };
    const adapterVersion = process.env.npm_package_version ?? 'unknown';
    const mcVersion = bot.version ?? 'unknown';
    console.log(`[mc] bot spawned at ${JSON.stringify(botPos())} — adapter v${adapterVersion}, MC ${mcVersion}, mineflayer ${require('mineflayer/package.json').version}`);
    sendEvent('spawn', { ...botPos(), hp: bot.health, food: bot.food });
    emitGameModeEvent(bot, sendEvent, logStructured);
    // Sprint 57: Send full inventory on spawn so C# starts with accurate
    // inventory state. Previously inventory was only sent on explicit GetStatus
    // requests, causing the agent to report "Inventory is empty" on startup
    // even when the bot has items from creative mode or prior sessions.
    sendBotStatus();
  }, () => {
    watchInventory(bot, player => {
      if (player === bot && player.entity) sendBotStatus();
    });
  });

  let lastObservation;
  bot.on('time', () => {
    if (!bot.entity?.position || !bot.health) return;
    const observation = nightObservations(bot);
    const key = JSON.stringify(observation);
    if (key !== lastObservation) {
      lastObservation = key;
      sendBotStatus();
    }
  });
  bot.on('health', () => sendEvent('health', { hp: bot.health, food: bot.food }));
  bot.on('move',   () => sendEvent('move',   botPos()));
  bot.on('death', () => {
    console.warn('[mc] bot died');
    forgetExit(bot);
    handleStop(true);
    sendEvent('death', botPos());
  });
  bot.on('kicked', (reason) => { console.warn('[mc] kicked:', reason); sendEvent('kicked', { reason }); });
  bot.on('error',  (e)      => {
    const message = e.message || e.code || String(e); // AggregateError (refused connection) has no message
    console.error('[mc] error:', message);
    sendEvent('error', { message });
  });
  bot.on('game', () => emitGameModeEvent(bot, sendEvent, logStructured));

  // Sprint 35 P0-A: emit itemCollected when the bot picks up a dropped item entity.
  bot.on('playerCollect', (collector, entity) => {
    if (collector.username !== bot.username) return;
    const drop = entity?.getDroppedItem?.();
    const itemName = drop?.name;
    if (!itemName) return; // Inventory snapshots reconcile pickups with missing metadata.
    const count = drop?.count ?? entity?.count ?? 1;
    sendEvent('itemCollected', { item: itemName, count });
    logStructured('debug', 'collect', 'item collected', { item: itemName, count });
  });

  // Sprint 55 Wave B/C: passive entity + block observation.
  companion = createCompanion(bot, createMovements);
  defendInReach(bot, logStructured);
  bot.on('physicsTick', scanNearbyEntities);
  bot.on('physicsTick', scanBlockBelow);

  // Last-known player positions. Mineflayer drops a player's entity once it leaves
  // tracking range, which left Leo unable to find a speaker who had walked off.
  bot.on('entityMoved', (entity) => {
    if (entity?.type === 'player' && entity.username) _lastPlayerPos.set(entity.username, entity.position.clone());
  });

  bot.on('chat', (username, message) => {
    // Sprint 38 P0-D (BUG-D): defensive try/catch
    try {
      if (username === bot.username) return;

      if (isSystemMessage(username, message)) {
        logStructured('debug', 'chat', 'system message filtered', { username, message });
        const gameModeMatch = message.match(/game mode to (.+)$/i);
        if (gameModeMatch) {
          const normalizedMode = normalizeGameMode(gameModeMatch[1]);
          if (normalizedMode) {
            sendEvent('gameMode', { mode: normalizedMode });
            logStructured('info', 'chat', 'gamemode detected', { mode: normalizedMode });
          }
        }
        const teleportMatch = message.match(/^Teleported\s+(\S+)\s+to\s+(\S+)/i);
        if (teleportMatch && teleportMatch[1].toLowerCase() === bot.username.toLowerCase()) {
          setTimeout(() => {
            if (bot.entity) {
              sendEvent('move', botPos());
              logStructured('info', 'chat', 'bot teleport detected — position update sent', botPos());
            }
          }, 100);
        }
        return;
      }

      const onlinePlayers = Object.keys(bot.players).filter(p => p !== bot.username).length;
      const playerEntity  = bot.players[username]?.entity;
      if (playerEntity) _lastPlayerPos.set(username, playerEntity.position.clone());
      const playerPos     = playerEntity?.position ?? _lastPlayerPos.get(username) ?? null;
      sendEvent('chat', {
        username,
        message,
        onlinePlayers,
        equipment: equipmentSummary(bot),
        conditions: 'Speaker mode: ' + (['survival','creative','adventure','spectator'][bot.players[username]?.gamemode] ?? 'unknown') +
          ', difficulty: ' + (bot.game.difficulty ?? 'unknown') + ', sky: ' + nightObservations(bot).timeOfDay,
        playerX: playerPos ? Math.floor(playerPos.x) : null,
        playerY: playerPos ? Math.floor(playerPos.y) : null,
        playerZ: playerPos ? Math.floor(playerPos.z) : null,
      });
    } catch (err) {
      console.error('[chat] handler error:', err.message);
      logStructured('error', 'chat', 'handler threw', { username, message, error: err.message });
    }
  });

  // Sprint 56 (TSK-0263): Reconnect on disconnect with exponential backoff.
  bot.on('end', (reason) => {
    console.warn(`[mc] disconnected: ${reason}`);
    logStructured('warn', 'reconnect', 'bot disconnected, will reconnect', { reason });
    sendEvent('disconnected', { reason, timestamp: new Date().toISOString() });

    if (_reconnectTimer) clearTimeout(_reconnectTimer);
    if (_shuttingDown) return;

    const delay = Math.min(
      RECONNECT_BASE_DELAY_MS * Math.pow(RECONNECT_BACKOFF_FACTOR, _reconnectAttempts),
      RECONNECT_MAX_DELAY_MS
    );
    _reconnectAttempts++;

    console.log(`[mc] reconnecting in ${(delay / 1000).toFixed(1)}s (attempt ${_reconnectAttempts})...`);
    logStructured('info', 'reconnect', 'scheduling reconnect', {
      attempt: _reconnectAttempts,
      delayMs: delay,
    });

    _reconnectTimer = setTimeout(() => {
      try {
        connectBot();
      } catch (err) {
        console.error(`[mc] reconnect failed: ${err.message}`);
        logStructured('error', 'reconnect', 'reconnect failed', {
          attempt: _reconnectAttempts,
          error: err.message,
        });
      }
    }, delay);
  });
}

// ── Helper functions (module scope — called from dispatch and event handlers) ──

function botPos() {
  const p = bot.entity?.position ?? { x: 0, y: 64, z: 0 };
  // Sprint 43 (P1-3): use Math.floor() instead of Math.round() so entity coordinates
  // map to the block the bot is actually standing ON (not the nearest block).
  return { x: Math.floor(p.x), y: Math.floor(p.y), z: Math.floor(p.z) };
}

/** Clamps a numeric tool argument to an integer range; a missing or non-numeric value uses the fallback. */
function clampInt(value, min, max, fallback) {
  const n = Number.isFinite(value) ? Math.trunc(value) : fallback;
  return Math.min(Math.max(min, n), max);
}

/** The bot's block shifted `ahead` blocks along its facing and `up` blocks vertically. Yaw 0 faces +Z. */
function areaScanCenter(ahead, up) {
  const base = botPos();
  const yaw = bot.entity?.yaw ?? 0;
  return {
    x: base.x + Math.round(-Math.sin(yaw) * ahead),
    y: base.y + up,
    z: base.z + Math.round(Math.cos(yaw) * ahead),
  };
}

/** Dropped item entities whose block lies within the box around `center`. */
function droppedItemsInBox(center, rx, ry, rz) {
  const items = [];
  for (const entity of Object.values(bot.entities ?? {})) {
    const drop = entity?.position ? entity.getDroppedItem?.() : null;
    if (!drop) continue;
    const x = Math.floor(entity.position.x), y = Math.floor(entity.position.y), z = Math.floor(entity.position.z);
    const inBox = Math.abs(x - center.x) <= rx && Math.abs(y - center.y) <= ry && Math.abs(z - center.z) <= rz;
    if (inBox) items.push({ x, y, z, name: drop.name, count: drop.count ?? 1 });
  }
  return items;
}

/** Total count of `itemName` the bot is carrying. */
function carriedCount(itemName) {
  return (bot.inventory?.items() ?? []).filter(i => i.name === itemName).reduce((sum, i) => sum + i.count, 0);
}

/** The nearest dropped item entity named `itemName` (any item when null) within `radius` of the bot. */
function findDroppedItemEntity(itemName, radius) {
  const origin = bot.entity?.position;
  if (!origin) return null;
  let nearest = null;
  let nearestDistance = radius;
  for (const entity of Object.values(bot.entities ?? {})) {
    const drop = entity?.position ? entity.getDroppedItem?.() : null;
    if (!drop || (itemName && drop.name !== itemName)) continue;
    const distance = origin.distanceTo(entity.position);
    if (distance <= nearestDistance) {
      nearest = entity;
      nearestDistance = distance;
    }
  }
  return nearest;
}


// Sprint 55 Wave C: find the surface Y at a given (x,z) by scanning downward
// from y=128 until a solid block is found. Returns null if the chunk is not loaded.
function findGroundY(x, z) {
  try {
    for (let y = 127; y >= -64; y--) {
      const block = bot.blockAt(toVec3(x, y, z));
      if (block && block.type !== 0) return y + 1;
    }
  } catch {
    // Chunk not loaded — return null, caller will use original Y
  }
  return null;
}

function sendBotStatus() {
  const invItems = bot.inventory?.items() ?? [];
  const invMap = {};
  for (const item of invItems) {
    invMap[item.name] = (invMap[item.name] ?? 0) + item.count;
  }
  const rawMode = bot?.game?.gameMode;
  const gameMode = rawMode != null ? normalizeGameMode(rawMode) : undefined;
  sendEvent('status', {
    ...botPos(),
    hp:   bot.health ?? 20,
    food: bot.food   ?? 20,
    inventory: invMap,
    nearTable: !!findTable(bot,C.CRAFT_TABLE_SEARCH_RADIUS),
    ...nightObservations(bot),
    canDigRefuge: !!bot.entity?.position && (!!refugePlan(bot) || safeDescent(bot,bot.entity.position.floored()) ||
      retreatSites(bot).some(p => safeDescent(bot,p))),
    ...(gameMode ? { gameMode } : {}),
  });
}

// ── Sprint 55 Wave B: Passive entity observation ──────────────────────────

const HOSTILE_MOB_NAMES = new Set([
  'zombie', 'zombie_villager', 'skeleton', 'creeper', 'spider', 'cave_spider',
  'witch', 'enderman', 'blaze', 'ghast', 'magma_cube', 'slime',
  'wither_skeleton', 'stray', 'husk', 'drowned', 'phantom',
  'pillager', 'vindicator', 'evoker', 'ravager', 'hoglin',
  'piglin', 'piglin_brute', 'zombified_piglin', 'guardian',
  'elder_guardian', 'silverfish', 'endermite', 'vex',
  'warden', 'breeze', 'bogged',
]);

// Sprint 55 Wave C: passive block observation state.
let _lastBlockScanAt = 0;
let _lastKnownBlockBelow = null;
let _lastEntityScanAt = 0;

let nextGearCheck = 0;
let nextAutoEatCheck = 0;
function scanNearbyEntities() {
  try {
    if (!bot?.entity) return;
    const now = Date.now();
    if (now - _lastEntityScanAt < C.ENTITY_SCAN_COOLDOWN_MS) return;
    _lastEntityScanAt = now;

    const botPosObj = botPos();
    const observed = [];
    const allEntities = Object.values(bot.entities ?? {});
    for (const e of allEntities) {
      if (!e || !e.position) continue;
      if (e === bot.entity || !['mob', 'object', 'player'].includes(e.type)) continue;
      const rawName = (e.name ?? e.mobType ?? '').toLowerCase();
      const itemType = e.getDroppedItem?.()?.name;
      const displayName = itemType
        ? `item:${itemType}` : (e.name ?? e.mobType ?? 'unknown');

      const dx = e.position.x - botPosObj.x;
      const dy = e.position.y - botPosObj.y;
      const dz = e.position.z - botPosObj.z;
      const dist = Math.sqrt(dx * dx + dy * dy + dz * dz);
      if (dist > C.ENTITY_SCAN_RADIUS) continue;

      observed.push({
        name: e.username ?? displayName,
        username: e.username,
        type: e.type,
        hostile: itemType ? false : HOSTILE_MOB_NAMES.has(rawName),
        x: Math.floor(e.position.x),
        y: Math.floor(e.position.y),
        z: Math.floor(e.position.z),
        distance: Math.round(dist * 10) / 10,
        ...(e.health != null ? { health: Math.round(e.health) } : {}),
      });
    }

    {
      observed.sort((a, b) => a.distance - b.distance);
      const hostileCount = observed.filter(e => e.hostile).length;
      if (!dispatching && bot.game.gameMode === 'survival' && bot.health > 0 &&
          Date.now() >= nextGearCheck && observed.some(e => e.hostile && e.distance <= 16)) {
        nextGearCheck = Date.now() + 5000;
        enqueueCommand({action:'equipArmor', arguments:{automatic:true}});
      }
      const isLowHealth = bot.health > 0 && bot.health <= AUTO_EAT_HEALTH_THRESHOLD;
      const isHungry = bot.food < MAX_FOOD_LEVEL;
      if (!dispatching && bot.game.gameMode === 'survival' && isLowHealth && isHungry &&
          Date.now() >= nextAutoEatCheck && edibleFood(bot.inventory.items())) {
        nextAutoEatCheck = Date.now() + AUTO_EAT_COOLDOWN_MS;
        enqueueCommand({action:'consume', arguments:{automatic:true}});
      }
      sendEvent('entityObserved', {
        entities: observed,
        botX: botPosObj.x, botY: botPosObj.y, botZ: botPosObj.z,
        timestamp: new Date().toISOString(),
      });
      logStructured('info', 'entity', 'entities observed', {
        count: observed.length,
        hostile: hostileCount,
        nearest: observed[0]?.name,
        distance: observed[0]?.distance,
      });
    }
  } catch (err) {
    console.error('[entity] scanNearbyEntities error:', err.message);
  }
}

function scanBlockBelow() {
  try {
    if (!bot?.entity) return;
    const now = Date.now();
    if (now - _lastBlockScanAt < 1000) return;
    _lastBlockScanAt = now;

    const pos = botPos();
    const block = bot.blockAt(toVec3(Math.floor(pos.x), Math.floor(pos.y) - 1, Math.floor(pos.z)));
    if (block) {
      const blockName = block.name ?? 'unknown';
      if (blockName !== _lastKnownBlockBelow) {
        _lastKnownBlockBelow = blockName;
        sendEvent('blockBelowChanged', {
          name: blockName,
          type: block.type ?? 0,
          x: Math.floor(pos.x),
          y: Math.floor(pos.y) - 1,
          z: Math.floor(pos.z),
          timestamp: new Date().toISOString(),
        });
      }
    }
  } catch {
    // Silent — blockAt can throw on unloaded chunks
  }
}

// ── Sprint 19: System message filtering ───────────────────────────────────────
// Server-generated messages (teleport confirmations, join/leave, time set, etc.)
// must never reach the LLM chat pipeline. In solo play, all messages pass the
// IsDirectedAtBot heuristic, so a teleport like "Teleported TheMasonX23 to Leo"
// triggers a 15-second Ollama call that returns null. Filter them at the source.

const SYSTEM_MESSAGE_PATTERNS = [
  /^Teleported\s+\S+\s+to\s+\S+/i,      // Teleport confirmations
  /^\S+\s+joined\s+the\s+game$/i,       // Join messages
  /^\S+\s+left\s+the\s+game$/i,         // Leave messages
  /^\[Server\]/i,                       // Server-prefixed messages
  /^Set\s+the\s+time\s+to\s+/i,         // Time set
  /^Set\s+\S+\s+game\s+mode\s+to\s+/i,  // Gamemode changes
  /^Killed\s+/i,                        // Kill notifications
  /^Gave\s+\d+\s+/i,                    // /give command confirmations
  /^Set\s+own\s+game\s+mode/i,          // Own gamemode change
  // Sprint 20: additional server-confirmation patterns observed in runtime
  /^Removed\s+\d+\s+items?\s+from\s+/i, // /clear response: "Removed 13 items from player Leo"
  /^Cleared\s+(?:\d+|\S+'s|the\s+inventory)/i, // /clear: "Cleared 64 items", "Cleared Leo's inventory", "Cleared the inventory of Leo"
  /^Gave\s+\S+\s+\d+\s+/i,             // /give alt: "Gave TheMasonX23 64 [Dirt]"
  /^\[?Gamerule\s+\S+\s+is\s+now\s+set\s+to:/i, // /gamerule feedback: "Gamerule doInsomnia is now set to: false]"
];

/**
 * Returns true if the message is a Minecraft server system message that should
 * not be forwarded to the C# chat pipeline.
 */
function isSystemMessage(username, message) {
  // No username or empty username = server message
  if (!username || username.trim() === '') return true;
  return SYSTEM_MESSAGE_PATTERNS.some(re => re.test(message));
}

// ── Initial bot connection ────────────────────────────────────────────────────
connectBot();

// ── Action dispatcher ─────────────────────────────────────────────────────────

async function dispatch({ action, arguments: args = {}, correlationId }) {
  const _dispatchStart = Date.now();
  logStructured('debug', 'dispatch', 'received', { action, args });
  // TSK-0165: emit actionStarted so C# can track action lifecycle granularly.
  sendEvent('actionStarted', { action, correlationId, timestamp: new Date().toISOString() });

  try {
  if (['move', 'mine', 'place', 'wander', 'craft', 'smelt', 'findFlatArea'].includes(action)) companion?.stop();
  if (['move','mine','wander','findFlatArea'].includes(action) && !(action === 'mine' && args.forShelter)) {
    try {
      await leaveShelter(bot, () => _stopRequested, HOSTILE_MOB_NAMES, args.playerCommand === true);
    } catch (err) {
      if (args.playerCommand === true && !_stopRequested) bot.chat("I couldn't leave the shelter. " + err.message + ".");
      throw err;
    }
  }
  switch (action) {
    case 'consume': {
      let consumed;
      try {
        consumed = await consumeFood(bot, () => _stopRequested);
      } catch (err) {
        if (!_stopRequested) bot.chat("I couldn't eat. " + err.message);
        throw err;
      }
      sendBotStatus();
      if (!consumed && !args.automatic && !_stopRequested) bot.chat("I'm already full.");
      sendEvent('consumeComplete', { consumed, correlationId });
      break;
    }
    case 'equipArmor': {
      const count = await gearUp(bot, () => _stopRequested);
      if (!args.automatic && !_stopRequested) bot.chat(equipmentSummary(bot));
      if (!count && args.automatic) break;
      sendBotStatus();
      break;
    }

    case 'move': {
      if (args.followPlayer) {
        const player = bot.players[args.followPlayer]?.entity;
        if (player && args.playerCommand === true) {
          try {
            await navigatePlayer(bot, player.position.floored(), createMovements(bot), pfGoals.GoalNear, () => _stopRequested);
          } catch (err) {
            if (!_stopRequested) bot.chat("I couldn't reach you to follow. " + err.message);
            sendEvent('moveComplete', { ...botPos(), correlationId, failed: true });
            throw err;
          }
        }
        const started = companion?.follow(args.followPlayer);
        if (!started) bot.chat("I can't see you anymore. Come closer and ask me again.");
        sendEvent('moveComplete', { ...botPos(), correlationId, failed: !started });
        break;
      }
      let { x, y, z } = args;
      if (x == null || y == null || z == null)
        throw new Error('move requires x, y, z');
      // Sprint 55 Wave C: clamp target Y to ground level if above ground.
      // Prevents "Took too long to decide path to goal" errors when the LLM
      // picks a Y value 3+ blocks above the actual ground surface.
      const surfaceY = args.playerCommand === true ? null : findGroundY(x, z);
      if (surfaceY != null && y > surfaceY) {
        logStructured('debug', 'move', 'clamped Y to surface level', { originalY: y, clampedY: surfaceY, x, z });
        y = surfaceY;
      }
      // Sprint 51: early-exit when already at target. pathfinder.goto() with
      // GoalNear(1) handles this internally but still incurs goal setup cost.
      const { x: bx, y: by, z: bz } = botPos();
      const dist = Math.sqrt((x - bx) ** 2 + (y - by) ** 2 + (z - bz) ** 2);
      if (dist <= 1.0 && !args.meetPlayer && !args.recoverDrops) {
        logStructured('debug', 'move', 'already at target', { x, y, z, botX: bx, botY: by, botZ: bz, dist });
        sendEvent('moveComplete', { ...botPos(), correlationId });
        break;
      }
      logStructured('info', 'move', 'navigating', { x, y, z, botX: bx, botY: by, botZ: bz, dist: dist.toFixed(1) });
      const movements = createMovements(bot);
      bot.pathfinder.setMovements(movements);
      // Sprint 60 (TSK-0346): Wrap goto() with try-catch so timeouts emit a
      // deterministic moveComplete failure event instead of silently dropping
      // the outcome (which left actions in Dispatched→SweepTimedOut orphan state).
      // The error IS re-thrown after the failure event so the outer drainQueue
      // catch also emits actionFailed for the C# outcome correlator.
      try {
        if (args.playerCommand === true) {
          const destination = toVec3(x,y,z);
          const navResult = await navigatePlayer(bot, destination, movements, pfGoals.GoalNear, () => _stopRequested, args.meetPlayer);
          if (navResult === 'near') {
            logStructured('info', 'move', 'already within reach of player; no path needed', { meetPlayer: args.meetPlayer ?? null, ...botPos() });
          }
          if (args.recoverDrops) {
            const visited = new Set();
            const total = () => bot.inventory.items().reduce((n,it)=>n+it.count,0);
            const before = total();
            for (let n=0;n<12 && !_stopRequested;n++) {
              const drop = bot.nearestEntity(e=>e.name==='item' && !visited.has(e.id) &&
                e.position.distanceTo(destination)<6);
              if (!drop) break;
              visited.add(drop.id);
              const p = drop.position.floored();
              if (!walkable(bot,p)) continue;
              await verifiedGoto(bot,new pfGoals.GoalNear(p.x,p.y,p.z,0),()=>_stopRequested,5000);
              await bot.waitForTicks(5);
            }
            sendBotStatus();
            if (!_stopRequested) bot.chat('At the death site. Inventory change during search: '+(total()-before)+' items.');
          }
        } else {
          await gotoOrEscape(bot, movements, new pfGoals.GoalNear(x,y,z,1), () => _stopRequested);
        }
        sendEvent('moveComplete', { ...botPos(), correlationId });
      } catch (err) {
        if (_stopRequested && err.name === 'GoalChanged') break;
        if (args.playerCommand === true && !_stopRequested) bot.chat("I couldn't reach you. " + err.message);
        const reasonCode = classifyError(err.message, 'move');
        logStructured('warn', 'move', 'goto failed', {
          x, y, z, reasonCode, message: err.message, correlationId,
        });
        sendEvent('moveComplete', {
          ...botPos(), correlationId,
          failed: true, reasonCode, message: err.message,
        });
        throw err; // Re-throw so drainQueue catch emits actionFailed
      }
      break;
    }

    case 'shelterActivity': {
      try { await shelterActivity(bot,args.choice,()=>_stopRequested); }
      finally { sendBotStatus(); }
      break;
    }

    case 'buildShelter': {
      companion?.stop();
      bot.pathfinder.setMovements(createMovements(bot));
      try {
        if (nightObservations(bot).inShelter) break;
        if (bot.health >= 10 && await enterNearbyRoom(bot,pfGoals.GoalBlock,()=>_stopRequested)) break;
        if (args.digRefuge === true) {
          if (refugePlan(bot)) {
            await repairRefuge(bot,()=>_stopRequested);
            break;
          }
          if (!safeDescent(bot,bot.entity.position.floored())) {
            await seekShelter(bot,()=>_stopRequested,pfGoals.GoalBlock);
            break;
          }
          await digRefuge(bot, () => _stopRequested);
        } else {
          await seekShelter(bot, () => _stopRequested, pfGoals.GoalBlock);
        }
      } catch (err) {
        if (!_stopRequested) bot.chat("I couldn't secure shelter. " + err.message);
        throw err;
      } finally {
        sendBotStatus();
      }
      break;
    }

    case 'mine': {
      const { block: blockName, count = 1 } = args;
      if (!blockName) throw new Error('mine requires block name');

      const shortName  = blockName.replace('minecraft:', '');
      const blockEntry = bot.registry.blocksByName[shortName];
      if (!blockEntry && shortName !== "#logs") throw new Error(`Unknown block: ${blockName}`);

      const movements = createMovements(bot);
      bot.pathfinder.setMovements(movements);

      if (args.forShelter === true && bot.game.gameMode === 'survival' &&
          (nightObservations(bot).inShelter || (bot.health >= 10 &&
            await enterNearbyRoom(bot,pfGoals.GoalBlock,()=>_stopRequested)))) {
        sendBotStatus();
        sendEvent('mineComplete',{block:blockName,mined:0,targetCount:count,correlationId});
        break;
      }
      const batch = harvestBatch(bot,shortName,count);
      const salvageOrigin = args.salvage ? bot.entity.position.clone() : null;
      let mined = 0;
      let pathFailures = 0;

      // Sprint 18: reset stop flag for this action
      const _mineStart = Date.now();
      logStructured('info', 'mine', 'start', { block: shortName, targetCount: count, pos: botPos() });

      const digFailures = new Map();
      const minHarvestY = shortName === 'dirt' ? Math.floor(bot.entity.position.y) - 1 : -Infinity;
      const acceptableIds = acceptableBlockIds(bot, shortName);
      if (!acceptableIds.length) throw new Error("No compatible log recipe in this version");
      let blockTargetPos = null;
      // A scan-then-mine names one exact block. It is consumed by the first iteration.
      let explicitPos = [args.x, args.y, args.z].every(Number.isInteger) ? toVec3(args.x, args.y, args.z) : null;

      if (!explicitPos && bot.game.gameMode==='survival' && !args.forShelter) {
        await collectSupplies(bot,batch,()=>_stopRequested);
        sendBotStatus();
      }
      while (mined < count && !batch.satisfied()) {
        // Sprint 18: check stop flag at start of each iteration
        if (_stopRequested) {
          console.log(`[mine] aborted by stop signal after ${mined}/${count} ${shortName}`);
          sendEvent('mineAborted', {
            block: shortName, mined, targetCount: count, correlationId,
          });
          return; // Exit dispatch — don't send a normal completion event
        }

        let targetPos;
        if (explicitPos) {
          const refusal = explicitTargetRefusal(bot, acceptableIds, explicitPos, digFailures, !!salvageOrigin);
          if (refusal) throw new Error(`${shortName} at (${explicitPos.x},${explicitPos.y},${explicitPos.z}) ${refusal}`);
          targetPos = { ...explicitPos, blockName: bot.blockAt(explicitPos).name };
          explicitPos = null;
        } else {
          targetPos = selectHarvestTarget(bot, acceptableIds, digFailures, minHarvestY, salvageOrigin);
        }
        if (!targetPos) {
          console.log(`[mine] no ${shortName} found (mined ${mined}/${count})`);
          const isLogBlock = shortName === '#logs' || shortName.endsWith('_log');
          const substituteIds = isLogBlock ? logIds(bot).filter(id => !acceptableIds.includes(id)) : [];
          const { structureBlocked, alternatives } = diagnoseMissingHarvest(bot, acceptableIds, substituteIds);
          logStructured('warn', 'mine', 'no blocks in range', {
            block: shortName, mined, targetCount: count,
            searchRadius: C.MINE_SEARCH_RADIUS_FAR, elapsedMs: Date.now() - _mineStart,
            structureBlocked, alternatives,
          });
          sendEvent('blockNotFound', { block: blockName, mined, correlationId, structureBlocked, alternatives });
          if (mined === 0) {
            const blockedNote = structureBlocked ? `; ${structureBlocked} in built structures were left alone` : '';
            const altNote = Object.keys(alternatives).length ? `; substitutes nearby: ${JSON.stringify(alternatives)}` : '';
            throw new Error(`No ${shortName} found within ${C.MINE_SEARCH_RADIUS_FAR} blocks${blockedNote}${altNote}`);
          }
          break;
        }

        // Sprint 40 P0-C: capture block position and actual block name for logging
        blockTargetPos = {
          bx: targetPos.x,
          by: targetPos.y,
          bz: targetPos.z,
        };
        logStructured('debug', 'mine', 'target selected', {
          block: shortName, actualBlock: targetPos.blockName,
          ...blockTargetPos, botPos: botPos(), correlationId,
        });

        try {
          await gotoOrEscape(bot,movements,
            new pfGoals.GoalNear(targetPos.x, targetPos.y, targetPos.z, 2),()=>_stopRequested);
          pathFailures = 0;
        } catch (e) {
          if (_stopRequested) {
            console.log(`[mine] aborted during navigation after ${mined}/${count} ${shortName}`);
            sendEvent('mineAborted', {
              block: shortName, mined, targetCount: count, correlationId,
            });
            return;
          }
          digFailures.set([targetPos.x, targetPos.y, targetPos.z].join(), C.MAX_DIG_FAILURES);
          pathFailures++;
          console.warn(`[mine] nav to ${shortName} failed (${pathFailures}/${C.MAX_MINE_PATH_FAILURES}): ${e.message}`);
          if (pathFailures >= C.MAX_MINE_PATH_FAILURES)
            throw new Error(`Pathfinding to ${shortName} failed ${C.MAX_MINE_PATH_FAILURES} times: ${e.message}`);
          await new Promise(r => setTimeout(r, C.INVENTORY_REFRESH_DELAY_MS));
          continue;
        }

        const fresh = bot.blockAt(toVec3(targetPos.x, targetPos.y, targetPos.z));
        if (!fresh || !acceptableIds.includes(fresh.type)) {
          await new Promise(r => setTimeout(r, 100));
          continue;
        }

        // Sprint 40 P0-C (Fix): skip this block if we've failed to dig it
        // too many times (prevents infinite retry loop).
        const digKey = `${targetPos.x},${targetPos.y},${targetPos.z}`;
        const prevDigFailures = digFailures.get(digKey) ?? 0;
        if (prevDigFailures >= C.MAX_DIG_FAILURES) {
          console.warn(`[mine] dig failed ${prevDigFailures}x at (${digKey}) — skipping block`);
          logStructured('warn', 'mine', 'dig retries exhausted, skipping block', {
            block: shortName, pos: digKey, failures: prevDigFailures, correlationId,
          });
          // Advance to next block — don't count this as mined
          await new Promise(r => setTimeout(r, 100));
          continue;
        }

        // Sprint 41: equip the best available tool before digging.
        // bot.pathfinder.bestHarvestTool(block) returns the Item directly or null if no tool helps.
        // If equip fails (e.g. tool is not in hotbar), dig bare-handed.
        try {
          const harvestTool = bot.pathfinder.bestHarvestTool(fresh);
          if (harvestTool) {
            try {
              await bot.equip(harvestTool, 'hand');
            } catch (equipErr) {
              logStructured('debug', 'mine', 'equip failed, digging bare-handed', {
                tool: harvestTool.name ?? 'unknown',
                error: equipErr.message,
              });
            }
          }
        } catch (toolErr) {
          logStructured('debug', 'mine', 'bestHarvestTool error, digging bare-handed', {
            error: toolErr.message,
          });
        }

        try {
          if (_stopRequested) return;
          const hazard = overheadHazard(bot, fresh.position);
          if (hazard || !canHarvest(bot, fresh.position, !!salvageOrigin)) {
            sendEvent('blockMineSkipped', {
              block: fresh.name, x: targetPos.x, y: targetPos.y, z: targetPos.z,
              reason: hazard ?? 'protected', correlationId,
            });
            digFailures.set(digKey, C.MAX_DIG_FAILURES);
            continue;
          }
          const heldToolCannotHarvest = bot.game.gameMode === "survival" && !fresh.canHarvest(bot.heldItem?.type ?? null);
          if (heldToolCannotHarvest) {
            sendEvent('blockMineSkipped', {
              block: fresh.name, x: targetPos.x, y: targetPos.y, z: targetPos.z,
              reason: 'heldToolCannotHarvest', correlationId,
            });
            digFailures.set(digKey, C.MAX_DIG_FAILURES);
            continue;
          }
          if (batch.satisfied()) break;
          const beforeDig = batch.inventory();
          await bot.dig(fresh);
          mined++;
          pathFailures = 0;
          // Reset dig failure count on success
          digFailures.delete(digKey);
          // Sprint 36: send delta count (1 per dig) instead of cumulative mined counter.
          // Sprint 40 P0-B: include block target position (blockPos) and bot position (pos).
          // Previously only botPos() was sent, making it impossible to know WHICH block was mined.
          // Sprint 40 P0-C (Fix): Report the ACTUAL mined block name (e.g. "grass_block") so
          // the C# ApplyBlockMined can map it to the correct drop ("dirt") via BlockToItemDrop.
          sendEvent('blockMined', {
            block: targetPos.blockName ?? shortName, count: 1,
            ...botPos(),                               // bot position (where the bot is standing)
            blockX: blockTargetPos.bx,                 // block position (where the block was)
            blockY: blockTargetPos.by,
            blockZ: blockTargetPos.bz,
            correlationId,
          });

          // TSK-0165: emit actionProgress after each block mined so C# can
          // track progress of long-running actions without waiting for completion.
          const percentComplete = Math.round((mined / count) * 100);
          sendEvent('actionProgress', {
            action: 'mine', mined, targetCount: count, percentComplete,
            correlationId, timestamp: new Date().toISOString(),
          });

          // Sprint 40 P0-B: Ensure the dropped item is collected.
          // After digging, the item entity appears at the block position. Wait briefly
          // for auto-pickup (bot within ~1 block range). If not collected, move to the
          // block position to force pickup. This prevents items falling through holes
          // or landing out of reach from being lost forever.
          if (await waitForPickup(batch,beforeDig,()=>_stopRequested,C.MINE_ITEM_PICKUP_WAIT_MS)) continue;
          if (_stopRequested) continue;
          // Check if the item at this block position is still an entity (not collected)
          // by looking for a dropped item entity near the dig position.
          const nearbyEntity = bot.nearestEntity(e => {
            if (e?.name !== 'item') return false;
            const dx = e.position.x - targetPos.x;
            const dy = e.position.y - targetPos.y;
            const dz = e.position.z - targetPos.z;
            return Math.abs(dx) <= 2 && Math.abs(dy) <= 2 && Math.abs(dz) <= 2;
          });
          if (nearbyEntity) {
            // Item entity still present — move closer to collect it
            try {
              await bot.pathfinder.goto(
                new pfGoals.GoalNear(
                  targetPos.x, targetPos.y, targetPos.z, 1)
              );
              // Wait a bit more for collection
              await waitForPickup(batch,beforeDig,()=>_stopRequested,C.MINE_ITEM_PICKUP_MOVE_WAIT_MS);
            } catch (err) {
              // Movement failed — item may still be picked up if bot is close enough
              console.debug('[mine] movement to collect item failed:', err && err.message);
              await new Promise(r => setTimeout(r, C.MINE_ITEM_PICKUP_REMOVE_BLOCK_MS));
            }
          }
        } catch (e) {
          if (_stopRequested) {
            console.log(`[mine] aborted after dig error`);
            sendEvent('mineAborted', {
              block: shortName, mined, targetCount: count, correlationId,
            });
            return;
          }
          // Sprint 40 P0-C (Fix): track dig failures per position so we don't
          // retry the same unbreakable block forever.
          digFailures.set(digKey, (digFailures.get(digKey) ?? 0) + 1);
          console.warn(`[mine] dig failed (${digFailures.get(digKey)}/${C.MAX_DIG_FAILURES}): ${e.message}`);
          logStructured('warn', 'mine', 'dig failed', {
            block: shortName, pos: digKey, failures: digFailures.get(digKey),
            error: e.message, correlationId,
          });
          await new Promise(r => setTimeout(r, 500));
        }
      }
      logStructured('info', 'mine', 'complete', {
        block: shortName, mined, targetCount: count, elapsedMs: Date.now() - _mineStart,
      });
      // Sprint 35 P0-B: emit mineComplete at the end of the mining loop — definitive signal.
      // Consumed by AgentBackgroundService to transition correlated action to Completed state.
      // Sprint 40 P0-B: include block position from the LAST mined block.
      sendBotStatus();
      sendEvent('mineComplete', {
        block: shortName, mined, targetCount: count,
        blockX: blockTargetPos?.bx,
        blockY: blockTargetPos?.by,
        blockZ: blockTargetPos?.bz,
        correlationId,
      });
      break;
    }

    case 'place': {
      // Sprint 56 (TSK-0270): reset stop flag so a prior emergency stop doesn't
      // cause this placement's pathfinder navigation to fail with "The goal was
      // changed before it could be completed!".

      const { x, y, z, material } = args;
      if (x == null || !material) throw new Error('place requires x, y, z, material');

      logStructured('info', 'place', 'start', { material, x, y, z, pos: botPos() });

      // Sprint 42 (TSK-0074): Check if target position already has the correct block.
      // If so, skip placement entirely — the block is already in the desired state.
      // If occupied by a different block, MINE IT first, then place the correct one.
      const targetPos = toVec3(x, y, z);
      const targetBlock = bot.blockAt(targetPos);
      const shortMat = material.replace('minecraft:', '');
      const wallTorch = shortMat==='torch' && ['east','west','north','south'].includes(args.facing);
      const expectedName = wallTorch ? 'wall_torch' : shortMat;
      if (targetBlock && targetBlock.type !== 0) {
        const targetBlockName = targetBlock.name;
        if (targetBlockName === expectedName && (!wallTorch || targetBlock.getProperties().facing===args.facing)) {
          logStructured('info', 'place', 'already placed', { material: shortMat, x, y, z });
          sendEvent('blockPlaced', { x, y, z, block: shortMat, correlationId });
          break;
        }

        // Sprint 52 (TSK-0124): wrong block in the way — mine it ONLY if it's
        // natural terrain (grass, dirt, stone, sand, etc.). NEVER mine blocks
        // that could be part of the blueprint or placed by the bot.
        //
        // The C# planner re-emits PlaceBlock for positions that already have
        // correctly placed blueprint blocks (doors, chests, torches, etc.)
        // because the checkpoint doesn't advance past failed placements.
        // Destructive mining would undo valid progress — TSK-0124 regression.
        //
        // Only these common world-gen blocks are safe to mine during building:
        const NATURAL_TERRAIN = new Set([
          // Dirt variants
          'grass_block', 'dirt', 'coarse_dirt', 'podzol', 'mycelium',
          'rooted_dirt', 'mud', 'muddy_mangrove_roots',
          // Stone variants (natural generation only — not cobblestone placed by bot)
          'stone', 'andesite', 'diorite', 'granite', 'deepslate',
          'tuff', 'calcite', 'dripstone_block', 'pointed_dripstone',
          // Sand variants
          'sand', 'red_sand', 'sandstone', 'red_sandstone',
          // Gravel & clay
          'gravel', 'clay',
          // Overworld surface
          'moss_block', 'moss_carpet',
          // Vegetation (also handled by C#-side TSK-0122 vegetation clearing)
          'short_grass', 'grass', 'tall_grass', 'fern', 'large_fern',
          'dandelion', 'poppy', 'blue_orchid', 'allium', 'azure_bluet',
          'red_tulip', 'orange_tulip', 'white_tulip', 'pink_tulip',
          'oxeye_daisy', 'cornflower', 'lily_of_the_valley', 'wither_rose',
          'sunflower', 'lilac', 'rose_bush', 'peony',
          'brown_mushroom', 'red_mushroom',
          'dead_bush', 'vine', 'glow_lichen',
          'snow', 'powder_snow',
          // Waterlogged / underwater
          'seagrass', 'tall_seagrass', 'kelp', 'kelp_plant',
          // Nether surface
          'netherrack', 'crimson_nylium', 'warped_nylium',
          'blackstone', 'basalt', 'soul_sand', 'soul_soil',
          'crimson_roots', 'warped_roots', 'nether_sprouts',
          'crimson_fungus', 'warped_fungus',
        ]);

        if (!NATURAL_TERRAIN.has(targetBlockName)) {
          // Block is not natural terrain — could be a blueprint block placed by
          // the bot (door, chest, torch, etc.) or a player-placed structure.
          // DO NOT mine it. Skip and let the planner adjust.
          logStructured('warn', 'place', 'terrain collision — non-natural block, skipping', {
            material: shortMat, x, y, z, existingBlock: targetBlockName,
            reason: 'nonTerrainBlock',
          });
          sendEvent('blockPlaceSkipped', { x, y, z, block: shortMat, existingBlock: targetBlockName, correlationId, reason: 'terrainOccupied' });
          break;
        }

        // Mine the natural terrain block, then place the correct one
        logStructured('info', 'place', 'mining natural terrain to replace', {
          existingBlock: targetBlockName, desiredBlock: shortMat, x, y, z,
        });
        try {
          await bot.pathfinder.goto(new pfGoals.GoalNear(x, y, z, 2));
          const bestTool = bot.pathfinder.bestHarvestTool(targetBlock);
          if (bestTool) await bot.equip(bestTool, 'hand');
          await bot.dig(targetBlock);
          logStructured('info', 'place', 'mined natural terrain, continuing to place', {
            existingBlock: targetBlockName, desiredBlock: shortMat,
          });
          // Target is now clear — fall through to normal placement flow below.
        } catch (e) {
          logStructured('error', 'place', 'failed to mine natural terrain', {
            existingBlock: targetBlockName, desiredBlock: shortMat, error: e.message,
          });
          sendEvent('blockPlaceSkipped', { x, y, z, block: shortMat, existingBlock: targetBlockName, correlationId, reason: 'terrainOccupied' });
          break;
        }
      }

      // GoalNear can end with feet or head occupying the requested block.
      // Minecraft refuses placement even when only the edge of a player's hitbox overlaps.
      const blocker = Object.values(bot.players).find(player=>{
        const e = player.entity;
        if (!e || e===bot.entity || player.gamemode===3) return false;
        const r = (e.width ?? 0.6)/2;
        const p = e.position;
        return p.x+r>x && p.x-r<x+1 && p.z+r>z && p.z-r<z+1 && p.y<y+1 && p.y+e.height>y;
      });
      if (blocker) {
        sendEvent('blockPlaceSkipped',{x,y,z,block:shortMat,correlationId,reason:'playerOccupied',existingBlock:blocker.username});
        break;
      }
      // Leave interaction range for partial arrival and avoid extra scaffolds.
      bot.pathfinder.setMovements(createMovements(bot));
      const stance = new pfGoals.GoalPlaceBlock(targetPos, bot.world, { range: 3.75, LOS: false });
      if (!stance.facesPos.length) {
        sendEvent('blockPlaceSkipped', { x, y, z, block: shortMat, correlationId, reason: 'noReference' });
        break;
      }
      // Don't dig a path through completed cells to place another one.
      // GoalPlaceBlock uses a grid-centred eye approximation. Check actual
      // reach when pathfinder finishes fractionally short of that grid cell.
      try {
        await verifiedGoto(bot,stance,()=>_stopRequested);
      } catch (error) {
        if (_stopRequested || error.name!=='NoPath') throw error;
        const eye = bot.entity.position.offset(0,bot.entity.eyeHeight ?? 1.62,0);
        const reachable = new pfGoals.GoalPlaceBlock(targetPos,bot.world,{range:4.25,LOS:false});
        if (!reachable.getFaceAndRef(eye) || reachable.isStandingIn(bot.entity.position.floored()))
          throw error;
      }
      if (_stopRequested) break;

      let item = bot.inventory.items().find(i => i.name === shortMat || i.name === material);
      if (!item && normalizeGameMode(bot.game?.gameMode) === 'creative') {
        item = await supplyCreativeBlock(bot, shortMat);
      }
      if (!item) {
        console.error(`[place] FAIL: ${material} not in inventory (gameMode=${bot.game?.gameMode}, inventory=[${bot.inventory.items().map(i=>i.name).join(',')}])`);
        throw new Error(`${material} not in inventory`);
      }
      await bot.equip(item, 'hand');

      // Sprint 41: use target-relative reference block detection.
      // Check each of the 6 faces adjacent to the TARGET (not relative to bot position).
      // The old code computed refPos from botPos + offset + (target - botPos), which was
      // mathematically correct (simplifies to target + offset) but fragile when the bot's
      // entity.position changed between goto() and the blockAt() calls.
      //
      // Sprint 54 Wave C: when args.facing is provided, prefer the face vector that
      // produces the desired orientation FIRST. Fall through to the full 6-face loop
      // if the preferred face has no solid reference block.
      const FACING_VECTORS = {
        north: { rx: 0, ry: 0, rz: -1, fx: 0,  fy: 0,  fz: 1  },  // place against south face → faces north
        south: { rx: 0, ry: 0, rz: 1,  fx: 0,  fy: 0,  fz: -1 },  // place against north face → faces south
        east:  { rx: -1, ry: 0, rz: 0, fx: 1,  fy: 0,  fz: 0  },  // place against west face → faces east
        west:  { rx: 1,  ry: 0, rz: 0, fx: -1, fy: 0,  fz: 0  },  // place against east face → faces west
        up:    { rx: 0, ry: 1,  rz: 0, fx: 0,  fy: -1, fz: 0  },  // place against bottom face → faces up
        down:  { rx: 0, ry: -1, rz: 0, fx: 0,  fy: 1,  fz: 0  },  // place against top face → faces down
      };

      const refFaces = [
        { rx: 0, ry: -1, rz: 0,  fx: 0,  fy: 1,  fz: 0  },  // ground below target
        { rx: 0, ry: 1,  rz: 0,  fx: 0,  fy: -1, fz: 0  },  // ceiling above target
        { rx: -1, ry: 0, rz: 0,  fx: 1,  fy: 0,  fz: 0  },  // west
        { rx: 1,  ry: 0, rz: 0,  fx: -1, fy: 0,  fz: 0  },  // east
        { rx: 0,  ry: 0, rz: -1, fx: 0,  fy: 0,  fz: 1  },  // north
        { rx: 0,  ry: 0, rz: 1,  fx: 0,  fy: 0,  fz: -1 },  // south
      ];

      // Sprint 54 Wave C: when facing is specified, try that face vector first.
      const preferredFace = args.facing ? FACING_VECTORS[args.facing] : null;
      const faceOrder = wallTorch
        ? refFaces.filter(f=>f.fx===({east:1,west:-1}[args.facing]??0) && f.fz===({north:-1,south:1}[args.facing]??0))
        : preferredFace
        ? [preferredFace, ...refFaces.filter(f =>
            f.rx !== preferredFace.rx || f.ry !== preferredFace.ry || f.rz !== preferredFace.rz)]
        : refFaces;

      if (preferredFace) {
        logStructured('debug', 'place', 'facing-aware placement', {
          x, y, z, material: shortMat, facing: args.facing,
          preferredRef: { rx: preferredFace.rx, ry: preferredFace.ry, rz: preferredFace.rz },
        });
      }

      let placed = false;
      let lastRefError = '';
      for (const { rx, ry, rz, fx, fy, fz } of faceOrder) {
        const refPos = toVec3(x + rx, y + ry, z + rz);
        const ref = bot.blockAt(refPos);
        if (!ref || ref.type === 0) {
          logStructured('debug', 'place', 'ref face empty', {
            target: { x, y, z }, refPos: { x: refPos.x, y: refPos.y, z: refPos.z },
            face: { fx, fy, fz },
          });
          continue;
        }
        try {
          logStructured('debug', 'place', 'attempt ref face', {
            target: { x, y, z },
            refBlock: { name: ref.name, pos: { x: ref.position.x, y: ref.position.y, z: ref.position.z } },
            face: { fx, fy, fz },
            botPos: botPos(),
          });
          // Sprint 41: use toVec3 for the face vector to match the Vec3 type
          // contract.
          if (shortMat.endsWith('_bed') && args.facing) {
            const yaw = { north:0, south:Math.PI, east:-Math.PI/2, west:Math.PI/2 }[args.facing];
            if (yaw == null || fy !== 1) continue;
            await bot.look(yaw, 0, true);
            await bot.waitForTicks(2);
            await bot._placeBlockWithOptions(ref,toVec3(fx,fy,fz),{forceLook:'ignore',swingArm:'right'});
          } else {
            await bot.placeBlock(ref, toVec3(fx, fy, fz));
          }
          placed = true;
          logStructured('info', 'place', 'success', {
            material: shortMat, x, y, z, refBlock: ref.name,
          });
          break;
        } catch (e) {
          lastRefError = e.message;
          logStructured('debug', 'place', 'ref face failed', {
            target: { x, y, z },
            refBlock: ref.name,
            face: { fx, fy, fz },
            error: e.message,
          });
        }
      }

      if (!placed) {
        logStructured('warn', 'place', 'cannot place — no reference block', {
          x, y, z, material: shortMat, lastRefError,
        });
        sendEvent('blockPlaceSkipped', { x, y, z, block: shortMat, correlationId, reason: 'noReference' });
        break;
      }
      const verifiedBlock = await verifyPlacement(targetPos, expectedName);
      if (verifiedBlock?.name !== expectedName || (wallTorch && verifiedBlock.getProperties().facing!==args.facing)) {
        const observedBlock = verifiedBlock?.name ?? 'air';
        logStructured('error', 'place', 'verification mismatch', {
          target: { x, y, z }, material: shortMat, observedBlock, correlationId,
        });
        sendEvent('blockPlaceSkipped', {
          x, y, z, block: shortMat, existingBlock: observedBlock,
          correlationId, reason: 'placementMismatch',
        });
        break;
      }
      _botPlacedKeys.add(`${x},${y},${z}`);
      sendEvent('blockPlaced', { x, y, z, block: shortMat, correlationId });
      break;
    }

    case 'wander': {
      const { radius = 20, maxDistanceFromSpawn = 100 } = args;
      if (args.patrol) {
        companion.patrol(radius);
        sendEvent('wanderComplete', { ...botPos(), correlationId });
        break;
      }
      const angle = Math.random() * 2 * Math.PI;
      const dist  = 5 + Math.random() * (radius - 5);

      const curX = bot.entity.position.x;
      const curZ = bot.entity.position.z;
      let tX = curX + Math.cos(angle) * dist;
      let tZ = curZ + Math.sin(angle) * dist;

      if (spawnPos && maxDistanceFromSpawn > 0) {
        const dxS = tX - spawnPos.x;
        const dzS = tZ - spawnPos.z;
        const distFromSpawn = Math.sqrt(dxS * dxS + dzS * dzS);
        if (distFromSpawn > maxDistanceFromSpawn) {
          const scale = maxDistanceFromSpawn / distFromSpawn;
          tX = spawnPos.x + dxS * scale;
          tZ = spawnPos.z + dzS * scale;
        }
      }

      // Sprint 18: reset stop flag; pathfinder.setGoal(null) in handleStop() will
      // cause goto() to throw, which is caught below — no extra check needed.
      logStructured('info', 'wander', 'start', {
        radius, maxDistanceFromSpawn, targetX: Math.round(tX), targetZ: Math.round(tZ),
        fromPos: botPos(),
      });

      const movements = createMovements(bot);
      bot.pathfinder.setMovements(movements);
      try {
        await bot.pathfinder.goto(
          new pfGoals.GoalNear(Math.round(tX), Math.round(bot.entity.position.y), Math.round(tZ), 2)
        );
        sendEvent('wanderComplete', { ...botPos(), targetX: Math.round(tX), targetZ: Math.round(tZ), correlationId });
      } catch (e) {
        if (_stopRequested) {
          console.log('[wander] aborted by stop signal');
          return;
        }
        console.warn(`[wander] pathfinding failed: ${e.message}`);
        sendEvent('wanderFailed', { message: e.message, ...botPos(), correlationId });
      }
      break;
    }

    case 'findFlatArea': {
      // Sprint 9: all tuning values are named constants with per-call overrides.
      const {
        radius      = C.FLAT_AREA_SCAN_RADIUS,
        minFlatArea = C.FLAT_AREA_MIN_SIZE,
        yAbove      = C.FLAT_AREA_Y_ABOVE,
        yBelow      = C.FLAT_AREA_Y_BELOW,
        maxSlope    = C.FLAT_AREA_MAX_SLOPE,
        scanOriginX, scanOriginY, scanOriginZ,
      } = args;

      // Sprint 37: if scanOrigin is provided, center the scan there instead of at
      // the bot's current position. This lets the C# side say "find flat ground
      // near X,Y,Z" rather than "find flat ground near wherever the bot is".
      const scanCenterX = scanOriginX != null ? scanOriginX : null;
      const scanCenterZ = scanOriginZ != null ? scanOriginZ : null;

      let botPosObj = botPos();
      const r       = Math.max(1, Math.min(radius, 64));
      const minArea = Math.max(1, Math.min(minFlatArea, 256));

      // Sprint 18: reset stop flag for this scan

      // Sprint 35: wait for chunks to load before scanning. The bot may have just
      // moved to this area and blockAt() returns null for unloaded chunks, which
      // produces an empty height map and a false "no flat area" result.
      // Uses a custom wait that covers the full scan radius (not just the default
      // 5x5 chunk window from bot.waitForChunksToLoad).
      const chunkRadius = Math.ceil(r / 16) + 2; // +2 for safety margin (Sprint 37: increased from +1 for boundary chunks)
      try {
        const pos = bot.entity?.position ?? { x: 0, y: 0, z: 0 };
        const chunkPosToCheck = new Set();
        const centerCX = Math.floor(pos.x / 16);
        const centerCZ = Math.floor(pos.z / 16);
        for (let cx = centerCX - chunkRadius; cx <= centerCX + chunkRadius; cx++) {
          for (let cz = centerCZ - chunkRadius; cz <= centerCZ + chunkRadius; cz++) {
            const col = bot.world.getColumn(cx, cz);
            if (!col) chunkPosToCheck.add(`${cx},${cz}`);
          }
        }
        if (chunkPosToCheck.size > 0) {
          await new Promise((resolve, reject) => {
            const timeout = setTimeout(() => {
              bot.world.off('chunkColumnLoad', waitForLoad);
              reject(new Error(`Timeout waiting for ${chunkPosToCheck.size} chunks`));
            }, 10000);
            function waitForLoad(columnCorner) {
              const cx = Math.floor(columnCorner.x / 16);
              const cz = Math.floor(columnCorner.z / 16);
              chunkPosToCheck.delete(`${cx},${cz}`);
              if (chunkPosToCheck.size === 0 || _stopRequested) {
                clearTimeout(timeout);
                bot.world.off('chunkColumnLoad', waitForLoad);
                resolve();
              }
            }
            bot.world.on('chunkColumnLoad', waitForLoad);
          });
        }
      } catch (err) {
        // If chunks time out, log and continue — scan will use whatever is loaded.
        console.warn('[findFlatArea] chunk load wait timed out — scanning with loaded chunks only', err && err.message);
        logStructured('warn', 'findFlatArea', 'chunk load timeout', { radius: r, error: err && err.message });
      }

      // Re-read position after chunk loading (bot may have settled)
      botPosObj = botPos();
      const _scanStart = Date.now();

      // Sprint 37: use scanOrigin as the scan center if provided, otherwise use botPos.
      const scanCenter = {
        x: scanCenterX ?? botPosObj.x,
        y: scanOriginY ?? botPosObj.y,
        z: scanCenterZ ?? botPosObj.z,
      };

      logStructured('info', 'findFlatArea', 'start', {
        radius: r, minArea, botPos: botPosObj, scanCenter,
      });

      // ── Height map ─────────────────────────────────────────────────────────
      // Sprint 18 fix: bot.blockAt() now calls pos.floored() internally in current
      // Mineflayer. Plain {x,y,z} objects fail with "pos.floored is not a function".
      // Use toVec3() which provides a compatible .floored() pass-through.

      /** @type {Map<string, {x:number, z:number, y:number}>} */
      const heightMap = new Map();

      // Sprint 37: direct ground check — seeds the height map with the block below
      // the bot's current position, ensuring at least one entry even if chunks
      // aren't fully loaded yet. Prevents false "area=0" on flat ground.
      const groundCheckPos = toVec3(botPosObj.x, botPosObj.y - 1, botPosObj.z);
      const groundBlock = bot.blockAt(groundCheckPos);
      if (groundBlock && groundBlock.boundingBox === 'block' && !C.LIQUID_BLOCK_NAMES.has(groundBlock.name)) {
        const aboveGround = bot.blockAt(toVec3(botPosObj.x, botPosObj.y, botPosObj.z));
        if (!aboveGround || aboveGround.name === 'air' || aboveGround.boundingBox === 'empty') {
          heightMap.set(`${botPosObj.x},${botPosObj.z}`, {
            x: botPosObj.x, z: botPosObj.z, y: botPosObj.y,
          });
          console.log(
            `[findFlatArea] direct ground hit at (${botPosObj.x},${botPosObj.y},${botPosObj.z})` +
            ` block=${groundBlock.name}`
          );
        }
      }

      let columnIdx = 0;

      // Columns holding the bot's own placed blocks are not open ground.
      const botBuiltColumns = new Set();
      for (const key of _botPlacedKeys) {
        const [px, , pz] = key.split(',').map(Number);
        botBuiltColumns.add(`${px},${pz}`);
      }

      for (let dx = -r; dx <= r; dx++) {
        // Sprint 18: check stop flag every outer column strip
        if (_stopRequested) {
          console.log('[findFlatArea] aborted by stop signal');
          return;
        }

        for (let dz = -r; dz <= r; dz++) {
          if (++columnIdx % 200 === 0) {
            await new Promise(resolve => setImmediate(resolve));
          }

          const cx = scanCenter.x + dx;
          const cz = scanCenter.z + dz;
          if (botBuiltColumns.has(`${cx},${cz}`)) continue;

          for (let cy = scanCenter.y + yAbove; cy >= scanCenter.y - yBelow; cy--) {
            // Sprint 18: use toVec3 so bot.blockAt() gets .floored() method
            const block = bot.blockAt(toVec3(cx, cy, cz));
            if (!block) continue;

            if (block.name !== 'air'
                && block.boundingBox === 'block'
                && !C.LIQUID_BLOCK_NAMES.has(block.name)) {
              // Sprint 18: use toVec3 for the above-block check too
              const above = bot.blockAt(toVec3(cx, cy + 1, cz));
              if ((!above || above.name === 'air' || above.boundingBox === 'empty')
                  && !C.LIQUID_BLOCK_NAMES.has(above?.name ?? '')) {
                heightMap.set(`${cx},${cz}`, { x: cx, z: cz, y: cy + 1 });
                break;
              }
            }
          }
        }
      }

      // ── Flood-fill: find connected flat components ─────────────────────────

      /** @param {{y:number}|undefined} a @param {{y:number}|undefined} b */
      const isFlatNeighbour = (a, b) => a && b && Math.abs(a.y - b.y) <= 1;

      const visited      = new Set();
      let bestCandidate  = null;
      let bestScore      = 0;

      for (const [key, col] of heightMap) {
        if (visited.has(key)) continue;

        /** @type {Array<{x:number, z:number, y:number}>} */
        const component = [];
        const queue     = [col];
        visited.add(key);

        while (queue.length > 0) {
          const cur = queue.shift();
          component.push(cur);

          for (const [ndx, ndz] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
            const nk  = `${cur.x + ndx},${cur.z + ndz}`;
            const nbr = heightMap.get(nk);
            if (nbr && !visited.has(nk) && isFlatNeighbour(cur, nbr)) {
              visited.add(nk);
              queue.push(nbr);
            }
          }
        }

        if (component.length < minArea) continue;

        const yValues = component.map(c => c.y);
        const yMin    = Math.min(...yValues);
        const yMax    = Math.max(...yValues);
        const yRange  = yMax - yMin;

        if (yRange > maxSlope) continue;

        const minX  = Math.min(...component.map(c => c.x));
        const maxX  = Math.max(...component.map(c => c.x));
        const minZ  = Math.min(...component.map(c => c.z));
        const maxZ  = Math.max(...component.map(c => c.z));
        const bboxW = maxX - minX + 1;
        const bboxD = maxZ - minZ + 1;

        const compactness = component.length / (bboxW * bboxD);
        const flatness    = maxSlope > 0 ? 1 - yRange / maxSlope : 1;
        // Sprint 37: proximity penalty — closer to scan center is preferred.
        // This prevents the scanner from choosing a far-away tower top over
        // nearby ground-level flat patches.
        const compCenterX = (minX + maxX) / 2;
        const compCenterZ = (minZ + maxZ) / 2;
        const distFromCenter = Math.sqrt(
          (compCenterX - scanCenter.x) ** 2 +
          (compCenterZ - scanCenter.z) ** 2
        );
        const maxPossibleDist  = Math.sqrt(2) * r;
        const proximity        = Math.max(0, 1 - distFromCenter / maxPossibleDist);
        const score       = component.length * (
          C.FLAT_SCORE_WEIGHTS.area        +
          C.FLAT_SCORE_WEIGHTS.compactness * compactness +
          C.FLAT_SCORE_WEIGHTS.flatness    * flatness +
          C.FLAT_SCORE_WEIGHTS.proximity   * proximity
        );

        if (score > bestScore) {
          bestScore = score;
          const avgY = Math.round(yValues.reduce((s, y) => s + y, 0) / yValues.length);
          bestCandidate = {
            x: Math.round((minX + maxX) / 2),
            y: avgY,
            z: Math.round((minZ + maxZ) / 2),
            area: component.length,
            minX, maxX, minZ, maxZ,
            yRange,
            compactness: Math.round(compactness * 100) / 100,
          };
        }
      }

      if (bestCandidate) {
        sendEvent('flatAreaFound', { ...bestCandidate, searchedRadius: r, correlationId }); // Sprint 35 P0-C: include searchedRadius so C# DecomposeBuild can gate retry
        const scanElapsed = Date.now() - _scanStart;
        const distFromCenter = Math.sqrt(
          ((bestCandidate.minX + bestCandidate.maxX) / 2 - scanCenter.x) ** 2 +
          ((bestCandidate.minZ + bestCandidate.maxZ) / 2 - scanCenter.z) ** 2
        );
        console.log(
          `[findFlatArea] best at (${bestCandidate.x},${bestCandidate.y},${bestCandidate.z})` +
          ` area=${bestCandidate.area} yRange=${bestCandidate.yRange}` +
          ` compact=${bestCandidate.compactness} score=${bestScore.toFixed(1)}` +
          ` distFromCenter=${distFromCenter.toFixed(1)} (${scanElapsed}ms)`
        );
        logStructured('info', 'findFlatArea', 'found', {
          ...bestCandidate, score: +bestScore.toFixed(1), columns: columnIdx, elapsedMs: scanElapsed,
        });
      } else {
        const heightMapSize = heightMap.size;
        // Sprint 36: when heightMap is empty, the world may not be fully loaded.
        // Log diagnostics: bot position, loaded chunk count, and a sample blockAt
        // at the bot's feet to distinguish "chunks not loaded" from "no flat terrain".
        const feetBlock = bot.blockAt(toVec3(botPosObj.x, botPosObj.y - 1, botPosObj.z));
        const feetBlockName = feetBlock?.name ?? 'null';
        const loadedChunkCount = [...Array(chunkRadius * 2 + 1).keys()].reduce((count, dx) => {
          const cx = Math.floor(botPosObj.x / 16) + dx - chunkRadius;
          return count + [...Array(chunkRadius * 2 + 1).keys()].filter(dz => {
            const cz = Math.floor(botPosObj.z / 16) + dz - chunkRadius;
            return !!bot.world.getColumn(cx, cz);
          }).length;
        }, 0);
        console.warn(
          `[findFlatArea] no qualifying flat area found ` +
          `(min=${minArea}, maxSlope=${maxSlope}, radius=${r}, ` +
          `columns=${columnIdx}, heightMap=${heightMapSize})` +
          ` botPos=(${botPosObj.x},${botPosObj.y},${botPosObj.z})` +
          ` feetBlock=${feetBlockName} loadedChunks=${loadedChunkCount}`
        );
        logStructured('warn', 'findFlatArea', 'no qualifying area', {
          minArea, maxSlope, radius: r, columns: columnIdx,
          heightMapSize, elapsedMs: Date.now() - _scanStart,
          botPos: botPosObj, feetBlock: feetBlockName, loadedChunks: loadedChunkCount,
        });
        // Sprint 19: include searchedRadius so C# can distinguish "searched small area"
        // from "searched large area". DecomposeBuild uses this to expand radius on retry.
        sendEvent('flatAreaFound', {
          x: botPosObj.x, y: botPosObj.y + 1, z: botPosObj.z,
          area: 0, minX: botPosObj.x, maxX: botPosObj.x, minZ: botPosObj.z, maxZ: botPosObj.z,
          yRange: 0, compactness: 0, searchedRadius: r, correlationId,
        });
      }
      break;
    }

    case 'status':
      sendBotStatus();
      break;

    case 'chat':
      // Sprint 40 P0-B: guard against bot.chat() being called before bot has spawned.
      // The startup announcement can arrive before bot.entity is initialized.
      if (!bot.entity) {
        console.warn('[chat] bot not spawned yet — retrying after 500ms');
        logStructured('warn', 'chat', 'deferred — bot not spawned', { message: args.message });
        await new Promise(r => setTimeout(r, 500));
        if (!bot.entity) {
          console.error('[chat] bot still not spawned after retry — dropping message');
          sendEvent('error', { action: 'chat', message: 'bot not spawned yet', correlationId });
          break;
        }
      }
      try {
        bot.chat(args.message ?? '');
      } catch (e) {
        console.error(`[chat] failed to send message: ${e.message}`);
        sendEvent('error', { action: 'chat', message: e.message, correlationId });
      }
      break;

    case 'craft': {
      const { item: itemName, count = 1, tableSearchRadius = C.CRAFT_TABLE_SEARCH_RADIUS } = args;
      if (!itemName) throw new Error('craft requires item');

      const itemEntry = bot.registry.itemsByName[itemName];
      if (!itemEntry) throw new Error(`Unknown item: ${itemName}`);

      let recipes = bot.recipesFor(itemEntry.id, null, count, true);
      let prerequisites = [];
      let prerequisiteSummary = [];      if (!recipes || recipes.length === 0) {
        prerequisites = await craftMissingPrerequisites(bot, itemEntry.id, count, C.CRAFT_PREREQUISITE_MAX_DEPTH) ?? [];
        recipes = bot.recipesFor(itemEntry.id, null, count, true);
      }
      if (!recipes || recipes.length === 0) {
        const { message, missing } = describeMissingRecipe(bot, itemEntry.id, itemName, count);
        logStructured('warn', 'craft', message, { item: itemName, count, missing, correlationId });
        throw new Error(message);
      }
      if (prerequisites.length > 0) {
        prerequisiteSummary = prerequisites.map(step => `${step.batches}x ${bot.registry.items[step.itemId]?.name ?? step.itemId}`);
        logStructured('info', 'craft', `Crafted prerequisites for ${count}x ${itemName}: ${prerequisiteSummary.join(', ')}`, { item: itemName, prerequisites: prerequisiteSummary, correlationId });
      }

      const recipe = recipes[0];
      let craftingTable = null;

      if (recipe.requiresTable) {
        const tableId = bot.registry.blocksByName['crafting_table']?.id;
        if (tableId == null) throw new Error('crafting_table not found in registry');

        craftingTable = findTable(bot,tableSearchRadius) ?? await placeTable(bot,()=>_stopRequested);

        const movements = createMovements(bot);
        bot.pathfinder.setMovements(movements);
        await gotoOrEscape(bot,createMovements(bot),new pfGoals.GoalNear(
          craftingTable.position.x,
          craftingTable.position.y,
          craftingTable.position.z,
          C.CRAFT_TABLE_REACH_DISTANCE
        ),()=>_stopRequested);

        craftingTable = bot.blockAt(craftingTable.position);
        if (!craftingTable || craftingTable.type !== tableId)
          throw new Error('Crafting table not found after navigation');
      }

      // Planner counts are requested output units. Mineflayer counts batches.
      const batches = Math.ceil(count / (recipe.result.count || 1));
      const countBefore = bot.inventory.count(itemEntry.id, null);
      await bot.craft(recipe, batches, craftingTable);
      const producedCount = await waitForInventoryGain(bot, itemEntry.id, countBefore, count);
      if (producedCount < count) {
        const message = `Craft of ${itemName} reported success but produced ${producedCount}/${count} in inventory`;
        logStructured('warn', 'craft', message, { item: itemName, count, producedCount, correlationId });
        throw new Error(message);
      }
      sendEvent('craftComplete', { item: itemName, count, prerequisites: prerequisiteSummary, correlationId });
      console.log(`[craft] crafted ${count}x ${itemName}`);
      sendBotStatus(); // Sprint 35 P0-A: refresh inventory after crafting (no craftedItem event yet)
      break;
    }

    case 'smelt': {
      const { item: inputName, count = 1, fuel = 'coal' } = args;
      if (!inputName) throw new Error('smelt requires item');

      const furnaceId = bot.registry.blocksByName['furnace']?.id;
      if (furnaceId == null) throw new Error('furnace not found in registry');

      let furnaceBlock = bot.findBlock({ matching: furnaceId, maxDistance: C.FURNACE_SEARCH_RADIUS });
      if (!furnaceBlock) throw new Error(`No furnace found within ${C.FURNACE_SEARCH_RADIUS} blocks`);

      const movements = createMovements(bot);
      bot.pathfinder.setMovements(movements);
      await gotoOrEscape(bot,createMovements(bot),new pfGoals.GoalNear(
        furnaceBlock.position.x, furnaceBlock.position.y, furnaceBlock.position.z,
        C.FURNACE_REACH_DISTANCE
      ),()=>_stopRequested);

      furnaceBlock = bot.blockAt(furnaceBlock.position);
      if (!furnaceBlock || furnaceBlock.type !== furnaceId)
        throw new Error('Furnace not found after navigation');

      const furnace = await bot.openFurnace(furnaceBlock);

      try {
        if (!furnace.fuelItem()) {
          const fuelItem = bot.inventory.items().find(i => i.name === fuel);
          if (fuelItem) await furnace.putFuel(fuelItem.type, null, Math.min(fuelItem.count, 8));
        }

        const inputItem = bot.inventory.items().find(i => i.name === inputName);
        if (!inputItem) throw new Error(`${inputName} not found in inventory`);

        const toSmelt = Math.min(inputItem.count, count);
        await furnace.putInput(inputItem.type, null, toSmelt);

        const outputName = await new Promise((resolve, reject) => {
          const timeout = setTimeout(
            () => reject(new Error(`Smelting timed out after ${C.SMELT_TIMEOUT_MS}ms`)),
            C.SMELT_TIMEOUT_MS
          );
          const check = () => {
            const out = furnace.outputItem();
            if (out) { clearTimeout(timeout); resolve(out.name); }
          };
          furnace.on('update', check);
          check();
        });

        if (furnace.outputItem()) await furnace.takeOutput();
        sendEvent('smeltComplete', { item: inputName, result: outputName, count: toSmelt, correlationId });
        console.log(`[smelt] smelted ${toSmelt}x ${inputName} → ${outputName}`);
        sendBotStatus(); // Sprint 35 P0-A: refresh inventory after smelting
      } finally {
        furnace.close();
      }
      break;
    }

    case 'findReachableBlock': {
      // Sprint 40 P0-B: Find the nearest DirtBlock that the bot can pathfind to.
      // Returns position + reachability info so the planner can make informed decisions.
      const { block: blockName, maxDistance = C.MINE_SEARCH_RADIUS_NEAR } = args;
      if (!blockName) throw new Error('findReachableBlock requires block name');

      const shortName  = blockName.replace('minecraft:', '');
      const blockEntry = bot.registry.blocksByName[shortName];
      if (!blockEntry) throw new Error(`Unknown block: ${blockName}`);
      const blockId = blockEntry.id;

      const botPosObj = botPos();
      const movements = createMovements(bot);
      bot.pathfinder.setMovements(movements);

      // Find all matching blocks within range
      const candidates = bot.findBlocks({
        matching: blockId,
        maxDistance: Math.min(maxDistance, C.MINE_SEARCH_RADIUS_FAR),
        count: C.REACHABLE_BLOCK_MAX_CANDIDATES,
      });

      if (!candidates || candidates.length === 0) {
        sendEvent('blockNotFound', { block: blockName, mined: 0, correlationId });
        throw new Error(`No ${shortName} found within ${maxDistance} blocks`);
      }

      // Sort by Euclidean distance from bot
      candidates.sort((a, b) => {
        const da = Math.sqrt(
          (a.x - botPosObj.x) ** 2 + (a.y - botPosObj.y) ** 2 + (a.z - botPosObj.z) ** 2);
        const db = Math.sqrt(
          (b.x - botPosObj.x) ** 2 + (b.y - botPosObj.y) ** 2 + (b.z - botPosObj.z) ** 2);
        return da - db;
      });

      // Check each candidate for pathfinding reachability (up to the limit)
      let reachableBlock = null;
      let reachableDistance = Infinity;
      let reachablePathDist = Infinity;

      for (const candidate of candidates) {
        if (_stopRequested) break;

        try {
          const pathResult = await bot.pathfinder.getPathTo(
            movements,
            new pfGoals.GoalNear(candidate.x, candidate.y, candidate.z, C.REACHABLE_BLOCK_GOTO_TOLERANCE),
            { timeout: C.REACHABLE_BLOCK_PATH_TIMEOUT_MS }
          );

          if (pathResult && pathResult.status === 'success') {
            const euclideanDist = Math.sqrt(
              (candidate.x - botPosObj.x) ** 2 +
              (candidate.y - botPosObj.y) ** 2 +
              (candidate.z - botPosObj.z) ** 2);
            const pathDist = pathResult.path.length;

            if (pathDist < reachablePathDist) {
              reachableBlock = candidate;
              reachableDistance = euclideanDist;
              reachablePathDist = pathDist;
            }
          }
        } catch (err) {
          // Pathfinding failed for this candidate — try next. Log minimal debug info.
          console.debug('[findReachableBlock] pathfinding failed for candidate:', candidate, err && err.message);
          continue;
        }
      }

      if (reachableBlock) {
        sendEvent('reachableBlockFound', {
          block: shortName,
          x: reachableBlock.x,
          y: reachableBlock.y,
          z: reachableBlock.z,
          euclideanDistance: Math.round(reachableDistance * 100) / 100,
          pathDistance: reachablePathDist,
          correlationId,
        });
        logStructured('info', 'findReachableBlock', 'found', {
          block: shortName,
          x: reachableBlock.x,
          y: reachableBlock.y,
          z: reachableBlock.z,
          euclideanDistance: Math.round(reachableDistance * 100) / 100,
          pathDistance: reachablePathDist,
        });
      } else {
        sendEvent('blockNotFound', { block: blockName, mined: 0, reason: 'unreachable', correlationId });
        throw new Error(`${shortName} found but none reachable within ${maxDistance} blocks`);
      }
      break;
    }

    // ── Sprint 55 Wave B: Environment query tools ─────────────────────────

    case 'queryBlocks': {
      const { x: x1, y: y1, z: z1, x2, y2, z2 } = args;
      if (x1 == null || y1 == null || z1 == null)
        throw new Error('queryBlocks requires x, y, z (single position) or x,y,z,x2,y2,z2 (bounding box)');

      // Bounding-box query: iterate from min to max corners.
      if (x2 != null && y2 != null && z2 != null) {
        const minX = Math.min(x1, x2), maxX = Math.max(x1, x2);
        const minY = Math.min(y1, y2), maxY = Math.max(y1, y2);
        const minZ = Math.min(z1, z2), maxZ = Math.max(z1, z2);

        const volume = (maxX - minX + 1) * (maxY - minY + 1) * (maxZ - minZ + 1);
        const maxVolume = 4096; // 16x16x16 -- protects against memory abuse
        if (volume > maxVolume)
          throw new Error(`Bounding box too large: ${volume} blocks (max ${maxVolume})`);

        const blocks = [];
        for (let bx = minX; bx <= maxX; bx++) {
          for (let by = minY; by <= maxY; by++) {
            for (let bz = minZ; bz <= maxZ; bz++) {
              const block = bot.blockAt(toVec3(bx, by, bz));
              if (block) {
                blocks.push({ x: bx, y: by, z: bz, name: block.name, type: block.type });
              }
            }
          }
        }
        logStructured('info', 'queryBlocks', 'bounding box result', {
          from: { x: minX, y: minY, z: minZ },
          to: { x: maxX, y: maxY, z: maxZ },
          found: blocks.length, volume, correlationId,
        });
        sendEvent('blocksQueried', { blocks, fromX: minX, fromY: minY, fromZ: minZ, toX: maxX, toY: maxY, toZ: maxZ, correlationId });
        break;
      }

      // Single-block query.
      const block = bot.blockAt(toVec3(x1, y1, z1));
      const blocks = block ? [{ x: x1, y: y1, z: z1, name: block.name, type: block.type }] : [];
      logStructured('debug', 'queryBlocks', 'single result', {
        x: x1, y: y1, z: z1, found: blocks.length, name: block?.name ?? 'air', correlationId,
      });
      sendEvent('blocksQueried', { blocks, fromX: x1, fromY: y1, fromZ: z1, toX: x1, toY: y1, toZ: z1, correlationId });
      break;
    }

    case 'scanBlocks': {
      // Read-only: lists nearest matching blocks with a harvest verdict so the planner can mine one explicitly.
      const { block: blockName, radius = C.MINE_SEARCH_RADIUS_FAR, limit = C.SCAN_BLOCKS_MAX_RESULTS } = args;
      if (!blockName) throw new Error('scanBlocks requires block name');
      const shortName = blockName.replace('minecraft:', '');
      const ids = acceptableBlockIds(bot, shortName);
      if (!ids.length) throw new Error(`Unknown block: ${blockName}`);
      const blocks = scanHarvestCandidates(bot, ids, Math.min(radius, C.MINE_SEARCH_RADIUS_FAR), limit);
      logStructured('info', 'scanBlocks', 'result', {
        block: shortName, found: blocks.length, harvestable: blocks.filter(b => b.harvestable).length,
      });
      sendEvent('blocksScanned', { block: shortName, radius, blocks, correlationId });
      break;
    }

    case 'scanArea': {
      // Read-only: every non-air block in a box around a center, plus dropped items inside it.
      // `radius` sets all three half-widths; rx/ry/rz override per axis. ahead/up offset the center.
      const rx = clampInt(args.rx ?? args.radius, 1, C.AREA_SCAN_MAX_HORIZONTAL_RADIUS, C.AREA_SCAN_DEFAULT_RADIUS);
      const rz = clampInt(args.rz ?? args.radius, 1, C.AREA_SCAN_MAX_HORIZONTAL_RADIUS, C.AREA_SCAN_DEFAULT_RADIUS);
      const ry = clampInt(args.ry ?? args.radius, 1, C.AREA_SCAN_MAX_VERTICAL_RADIUS, C.AREA_SCAN_DEFAULT_RADIUS);
      const ahead = clampInt(args.ahead, -C.AREA_SCAN_MAX_OFFSET, C.AREA_SCAN_MAX_OFFSET, 0);
      const up = clampInt(args.up, -C.AREA_SCAN_MAX_OFFSET, C.AREA_SCAN_MAX_OFFSET, 0);
      const center = areaScanCenter(ahead, up);
      const blocks = [];
      for (let dy = -ry; dy <= ry; dy++)
        for (let dz = -rz; dz <= rz; dz++)
          for (let dx = -rx; dx <= rx; dx++) {
            const x = center.x + dx, y = center.y + dy, z = center.z + dz;
            const block = bot.blockAt(toVec3(x, y, z));
            if (!block || block.name === 'air' || block.name === 'cave_air' || block.name === 'void_air') continue;
            blocks.push({ x, y, z, name: block.name });
          }
      const itemRx = Math.max(rx, C.AREA_SCAN_ITEM_MIN_HORIZONTAL_RADIUS);
      const itemRz = Math.max(rz, C.AREA_SCAN_ITEM_MIN_HORIZONTAL_RADIUS);
      const itemRy = Math.max(ry, C.AREA_SCAN_ITEM_MIN_VERTICAL_RADIUS);
      const items = droppedItemsInBox(center, itemRx, itemRy, itemRz);
      logStructured('info', 'scanArea', 'result', { center, rx, ry, rz, itemRx, itemRy, itemRz, ahead, up, found: blocks.length, items: items.length });
      sendEvent('areaScanned', { center, rx, ry, rz, blocks, items, correlationId });
      break;
    }

    case 'dropItem': {
      // Tosses items from the bot's inventory onto the ground at its feet.
      const itemName = args.item?.replace('minecraft:', '');
      if (!itemName) throw new Error('dropItem requires item');
      const held = bot.inventory.items().filter(i => i.name === itemName);
      const total = held.reduce((sum, i) => sum + i.count, 0);
      if (total === 0) throw new Error(`No ${itemName} in inventory to drop`);
      const count = clampInt(args.count, 1, total, total);
      await bot.toss(held[0].type, held[0].metadata, count);
      const position = botPos();
      logStructured('info', 'dropItem', 'result', { item: itemName, count, position });
      sendEvent('itemDropped', { item: itemName, count, position, correlationId });
      break;
    }

    case 'pickUpItem': {
      // Walks to the nearest matching dropped item and waits for the server to collect it.
      const itemName = args.item?.replace('minecraft:', '') ?? null;
      const radius = clampInt(args.radius, 1, C.ITEM_PICKUP_MAX_RADIUS, C.ITEM_PICKUP_DEFAULT_RADIUS);
      const target = findDroppedItemEntity(itemName, radius);
      if (!target) throw new Error(`No dropped ${itemName ?? 'item'} within ${radius} blocks`);
      const p = target.position;
      const droppedName = target.getDroppedItem?.()?.name ?? itemName;
      const carriedBefore = droppedName ? carriedCount(droppedName) : 0;
      await gotoOrEscape(bot, createMovements(bot),
        new pfGoals.GoalNear(Math.floor(p.x), Math.floor(p.y), Math.floor(p.z), 1), () => _stopRequested);
      const deadline = Date.now() + C.ITEM_PICKUP_WAIT_MS;
      while (bot.entities?.[target.id] === target && Date.now() < deadline && !_stopRequested)
        await new Promise(resolve => setTimeout(resolve, C.ITEM_PICKUP_POLL_MS));
      if (bot.entities?.[target.id] === target) {
        // A stale entity can linger after its stack was already collected; the inventory is the truth.
        const collected = droppedName ? carriedCount(droppedName) > carriedBefore : false;
        if (!collected)
          throw new Error(`Could not pick up ${droppedName ?? 'item'} at ${Math.floor(p.x)}, ${Math.floor(p.y)}, ${Math.floor(p.z)}`);
        logStructured('info', 'pickUpItem', 'stale_entity_collected', { item: droppedName, position: botPos() });
      }
      logStructured('info', 'pickUpItem', 'result', { item: itemName, position: botPos() });
      break;
    }

    case 'queryEntities': {
      const { radius = 16, entityType } = args;
      const botPosObj = botPos();
      const r = Math.min(radius, 64); // cap at 64-block radius

      const entities = [];
      const allEntities = Object.values(bot.entities ?? {});
      for (const e of allEntities) {
        if (!e || !e.position) continue;
        const dx = e.position.x - botPosObj.x;
        const dy = e.position.y - botPosObj.y;
        const dz = e.position.z - botPosObj.z;
        const dist = Math.sqrt(dx * dx + dy * dy + dz * dz);
        if (dist > r) continue;

        if (entityType && e.type !== entityType) continue;

        entities.push({
          name: e.name ?? e.mobType ?? e.type,
          type: e.type ?? 'unknown',
          x: Math.floor(e.position.x),
          y: Math.floor(e.position.y),
          z: Math.floor(e.position.z),
          distance: Math.round(dist * 10) / 10,
          ...(e.health != null ? { health: Math.round(e.health) } : {}),
          ...(e.username ? { username: e.username } : {}),
        });
      }

      entities.sort((a, b) => a.distance - b.distance);

      logStructured('info', 'queryEntities', 'result', {
        radius: r, entityType, found: entities.length, correlationId,
      });
      sendEvent('entitiesQueried', {
        entities,
        radius: r,
        entityType: entityType ?? null,
        botX: botPosObj.x, botY: botPosObj.y, botZ: botPosObj.z,
        correlationId,
      });
      break;
    }

    default:
      throw new Error(`Unknown action: ${action}`);
  }
  // TSK-0165: emit actionCompleted for successful dispatch (terminal success state).
  sendEvent('actionCompleted', {
    action,
    correlationId,
    timestamp: new Date().toISOString(),
  });
  } finally {
    logStructured('info', 'dispatch', 'done', { action, elapsedMs: Date.now() - _dispatchStart });
  }
}

// ── Graceful shutdown ─────────────────────────────────────────────────────────

function shutdown() {
  if (_shuttingDown) return;
  _shuttingDown = true;
  console.log('[adapter] shutting down');
  if (_reconnectTimer) clearTimeout(_reconnectTimer);
  try { bot.quit?.(); }
  catch (err) { console.warn('[adapter] quit failed (bot may not be connected):', err && err.message); }
  wss.close();
  // Let the disconnect packet reach the server before the process ends.
  setTimeout(() => process.exit(0), SHUTDOWN_FLUSH_MS);
}
process.on('SIGINT',  shutdown);
process.on('SIGTERM', shutdown);

// ── Crash guards (TSK-0388) ────────────────────────────────────────────────────
// Node.js 22+ terminates the process on unhandled rejections. These handlers
// ensure diagnostic logging before exit and attempt to notify the C# host.

/** Emit a fatal error event to C# before the process exits. */
function emitFatalError(origin, err) {
  const errorData = {
    error: err?.message ?? String(err),
    stack: err?.stack,
    origin,
  };
  logStructured('error', 'crash', `process ${origin}`, errorData);
  // Best-effort notification to C# host — process may already be in a bad state.
  try {
    if (agentSocket?.readyState === 1 /* OPEN */) {
      agentSocket.send(JSON.stringify({ event: 'adapterCrash', ...errorData }));
    }
  } catch (err) { console.debug('[adapter] adapterCrash notify failed (process shutting down):', err && err.message); }
}

process.on('unhandledRejection', (reason) => {
  emitFatalError('unhandledRejection', reason);
  // Node.js default: print warning. For a bot process, give a short grace
  // period for the crash event to be sent before the process terminates.
  setTimeout(() => process.exit(1), 500);
});

process.on('uncaughtException', (err) => {
  emitFatalError('uncaughtException', err);
  // An uncaught exception means the process state is unreliable. Exit
  // immediately after sending the crash notification.
  setTimeout(() => process.exit(1), 500);
});
