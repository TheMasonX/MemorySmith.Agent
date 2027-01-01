/**
 * config.js — Tunable constants for the MineflayerAdapter.
 *
 * Extracted from index.js Sprint 52 modularization (TSK-0166).
 * All numeric thresholds, radii, timeouts, and scoring weights live here.
 * Do not embed magic numbers in action handlers — add them here instead.
 */

// ── Mining ────────────────────────────────────────────────────────────────────

/** Search radius for first findBlock pass (same Y-level). */
export const MINE_SEARCH_RADIUS_NEAR    = 64;
/** Search radius for second findBlock pass (any Y-level). */
export const MINE_SEARCH_RADIUS_FAR     = 128;
/** Max consecutive pathfinder failures before aborting a mine operation. */
export const MAX_MINE_PATH_FAILURES     = 3;
/** Max consecutive dig failures before skipping a block. */
export const MAX_DIG_FAILURES          = 3;

// ── Item pickup ───────────────────────────────────────────────────────────────
// Sprint 40 P0-B: after mining a block, the bot waits for the item entity to
// appear and be auto-collected, then moves to the block position and waits again.

/** Wait after completing a dig for auto-pickup. */
export const MINE_ITEM_PICKUP_WAIT_MS           = 1000;
/** Wait after moving to the mined block's position. */
export const MINE_ITEM_PICKUP_MOVE_WAIT_MS      = 1500;
/** Wait after removing an obstruction above the mined block. */
export const MINE_ITEM_PICKUP_REMOVE_BLOCK_MS   = 300;

// ── Block scoring ─────────────────────────────────────────────────────────────
// Sprint 40 P0-C: Y-level preference scoring for findBestBlock.

/** Score penalty per Y-level away from the expected Y. */
export const MINE_Y_PENALTY_WEIGHT    = 5;
/** Max candidates in the same-Y-level pass. */
export const MINE_FIRST_PASS_COUNT    = 10;
/** Max candidates in the nearby-Y-level pass. */
export const MINE_SECOND_PASS_COUNT   = 20;

// ── Block mining aliases ──────────────────────────────────────────────────────
// Sprint 40 P0-C: when asked to mine a block, also accept blocks that drop the
// same item when mined. Key = target block, Value = acceptable block names.

export const BLOCK_MINING_ALIASES = Object.freeze({
  dirt: ['dirt', 'grass_block'],
});

// ── Reachability search ───────────────────────────────────────────────────────
// Sprint 40 P0-B: when looking for a reachable variant of a block.

export const REACHABLE_BLOCK_MAX_CANDIDATES     = 20;
export const REACHABLE_BLOCK_PATH_TIMEOUT_MS    = 5000;
export const REACHABLE_BLOCK_GOTO_TOLERANCE     = 2;

// ── Spatial block scan (scanBlocks) ──────────────────────────────────────────
// Lists the nearest matching blocks with a harvest verdict, so the planner can mine one explicitly.

export const SCAN_BLOCKS_CANDIDATE_LIMIT        = 32;
export const SCAN_BLOCKS_MAX_RESULTS            = 8;

// ── Area scan (scanArea) ─────────────────────────────────────────────────────
// Reports every non-air block in a box around a center point, plus dropped item entities inside it.
// The box half-widths are rx, ry, rz (cells = (2rx+1)(2ry+1)(2rz+1)). The center is the bot's block,
// optionally shifted `ahead` blocks along its facing and `up` blocks vertically.
export const AREA_SCAN_DEFAULT_RADIUS           = 3;
export const AREA_SCAN_MAX_HORIZONTAL_RADIUS    = 12;
export const AREA_SCAN_MAX_VERTICAL_RADIUS      = 6;
export const AREA_SCAN_MAX_OFFSET               = 12;
/** Dropped items are searched in at least this box, so an item just outside the block grid is still reported. */
export const AREA_SCAN_ITEM_MIN_HORIZONTAL_RADIUS = 8;
export const AREA_SCAN_ITEM_MIN_VERTICAL_RADIUS   = 4;

// ── Item drop and pickup (dropItem / pickUpItem) ─────────────────────────────
export const ITEM_PICKUP_DEFAULT_RADIUS         = 8;
export const ITEM_PICKUP_MAX_RADIUS             = 24;
/** How long to wait for a targeted dropped item to disappear after walking to it. */
export const ITEM_PICKUP_WAIT_MS                = 3000;
export const ITEM_PICKUP_POLL_MS                = 250;

// ── Entity observation (Sprint 55 Wave B) ─────────────────────────────────

/** Radius (blocks) within which hostile entities are reported. */
export const ENTITY_SCAN_RADIUS          = 32;
/** Minimum interval (ms) between entityObserved event emissions. */
export const ENTITY_SCAN_COOLDOWN_MS     = 3000;

// ── Crafting / smelting ───────────────────────────────────────────────────────

export const CRAFT_TABLE_SEARCH_RADIUS  = 8;
export const CRAFT_TABLE_REACH_DISTANCE = 2;
export const CRAFT_PREREQUISITE_MAX_DEPTH = 3; // nested intermediate crafts, e.g. log -> planks -> sticks
/** How long to wait for the server to confirm a craft result in the inventory before failing. */
export const CRAFT_RESULT_SETTLE_TIMEOUT_MS = 2000;
export const CRAFT_RESULT_POLL_INTERVAL_MS  = 100;
export const FURNACE_SEARCH_RADIUS      = 16;
export const FURNACE_REACH_DISTANCE     = 2;
/** Total timeout for smelt operations (all items). */
export const SMELT_TIMEOUT_MS           = 40_000;
export const INVENTORY_REFRESH_DELAY_MS = 500;

// ── Flat-area scan ────────────────────────────────────────────────────────────
// Sprint 19: increased default radius from 20 to 32. C# planner sends radius=48
// on retry after a zero-area result.

export const FLAT_AREA_SCAN_RADIUS      = 32;
export const FLAT_AREA_MIN_SIZE         = 25;
export const FLAT_AREA_Y_ABOVE          = 10;
export const FLAT_AREA_Y_BELOW          = 16;
export const FLAT_AREA_MAX_SLOPE        = 3;

// Sprint 37: weighted scoring prefers closer flat areas over distant platforms.
export const FLAT_SCORE_WEIGHTS = Object.freeze({
  area:        0.35,
  compactness: 0.20,
  flatness:    0.15,
  proximity:   0.30,
});

// ── Misc ──────────────────────────────────────────────────────────────────────

export const LIQUID_BLOCK_NAMES = new Set([
  'water', 'lava', 'flowing_water', 'flowing_lava',
]);
