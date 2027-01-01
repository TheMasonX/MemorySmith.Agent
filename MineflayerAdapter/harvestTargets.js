import * as C from './config.js';
import { canHarvest } from './harvestPolicy.js';
import { logIds } from './craftingStation.js';

// Registry ids a mine or scan of this block name may accept (aliases included).
export function acceptableBlockIds(bot, shortName) {
  if (shortName === '#logs') return logIds(bot);
  return (C.BLOCK_MINING_ALIASES[shortName] ?? [shortName])
    .map(name => bot.registry.blocksByName[name]?.id).filter(id => id != null);
}

const falling = /^(?:sand|red_sand|gravel|anvil|chipped_anvil|damaged_anvil|dragon_egg|.+_concrete_powder)$/;

export function overheadHazard(bot, position) {
  const above = bot.blockAt(position.offset(0, 1, 0));
  if (!above) return 'unknownAbove';
  if (C.LIQUID_BLOCK_NAMES.has(above.name)) return 'liquidAbove';
  if (falling.test(above.name) || above.name === 'scaffolding') return 'gravityAbove';
  return null;
}

// Search once per radius. A failed route is local to this action, so a future
// gather can retry that location after the terrain or the bot's position changes.
export function selectHarvestTarget(bot, matching, failures, minY = -Infinity, salvageOrigin = null) {
  const feet = bot.entity.position.floored();
  const score = p => Math.hypot(p.x - feet.x, p.z - feet.z) +
    Math.abs(p.y - feet.y + 1) * C.MINE_Y_PENALTY_WEIGHT;
  for (const [maxDistance, count] of [
    [C.MINE_SEARCH_RADIUS_NEAR, C.MINE_SECOND_PASS_COUNT],
    [C.MINE_SEARCH_RADIUS_FAR, C.MINE_SECOND_PASS_COUNT * 4]
  ]) {
    const candidates = bot.findBlocks({ matching, maxDistance, count });
    candidates.sort((a,b) => score(a) - score(b));
    for (const pos of candidates) {
      const { x, y, z } = pos;
      if (y < minY || (salvageOrigin && pos.distanceTo(salvageOrigin)>C.ITEM_PICKUP_MAX_RADIUS)) continue;
      if ((failures.get([x,y,z].join()) ?? 0) >= C.MAX_DIG_FAILURES) continue;
      if (!canHarvest(bot, pos, !!salvageOrigin) || overheadHazard(bot, pos)) continue;
      const block = bot.blockAt(pos);
      if (block && matching.includes(block.type)) return { x, y, z, blockName: block.name };
    }
  }
  return null;
}

// Returns why an explicitly named block cannot be mined, or null when it can.
export function explicitTargetRefusal(bot, matching, pos, failures, salvage = false) {
  const block = bot.blockAt(pos);
  if (!block || !matching.includes(block.type)) return 'is not a matching block';
  if ((failures.get([pos.x, pos.y, pos.z].join()) ?? 0) >= C.MAX_DIG_FAILURES) return 'already failed to dig';
  if (!canHarvest(bot, pos, salvage)) return 'is in a built structure';
  const hazard = overheadHazard(bot, pos);
  return hazard ? `has a hazard above (${hazard})` : null;
}

// Nearest matching blocks with a harvest verdict: reason is null when harvestable,
// otherwise 'structure' or the overhead hazard name. Read-only.
export function scanHarvestCandidates(bot, matching, maxDistance, limit) {
  const feet = bot.entity.position;
  return bot.findBlocks({ matching, maxDistance, count: C.SCAN_BLOCKS_CANDIDATE_LIMIT })
    .map(pos => {
      const block = bot.blockAt(pos);
      const reason = !canHarvest(bot, pos) ? 'structure' : overheadHazard(bot, pos);
      return {
        x: pos.x, y: pos.y, z: pos.z,
        name: block?.name ?? 'unknown',
        distance: Math.round(pos.distanceTo(feet) * 100) / 100,
        harvestable: reason === null,
        reason,
      };
    })
    .sort((a, b) => a.distance - b.distance)
    .slice(0, limit);
}

// Explains an empty search: candidates of the wanted block that the structure guard
// refused, and harvestable substitutes nearby. Runs only on the failure path.
export function diagnoseMissingHarvest(bot, matching, substituteIds, maxDistance = C.MINE_SEARCH_RADIUS_FAR) {
  const count = C.MINE_SECOND_PASS_COUNT * 4;
  const structureBlocked = bot.findBlocks({ matching, maxDistance, count })
    .filter(pos => !canHarvest(bot, pos)).length;
  const alternatives = {};
  if (substituteIds.length) {
    for (const pos of bot.findBlocks({ matching: substituteIds, maxDistance, count })) {
      if (!canHarvest(bot, pos)) continue;
      const name = bot.blockAt(pos)?.name;
      if (name) alternatives[name] = (alternatives[name] ?? 0) + 1;
    }
  }
  return { structureBlocked, alternatives };
}

export function harvestBatch(bot, block, count) {
  const drop = ({grass_block:'dirt',stone:'cobblestone'})[block] ?? block;
  const matches = name=>drop==='#logs' ? name?.endsWith('_log') || name?.endsWith('_stem') : name===drop;
  const inventory = () => bot.inventory.items().reduce((n,i)=>n+(matches(i.name) ? i.count : 0),0);
  const target = inventory()+count;
  return { matches, inventory, satisfied:()=>inventory()>=target };
}

export async function waitForPickup(batch, before, stopped, timeout) {
  const until = Date.now()+timeout;
  while (!stopped() && batch.inventory()<=before && Date.now()<until)
    await new Promise(resolve=>setTimeout(resolve,50));
  return batch.inventory()>before;
}
