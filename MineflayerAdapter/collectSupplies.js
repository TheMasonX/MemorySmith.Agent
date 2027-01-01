import pf from 'mineflayer-pathfinder';
import { ITEM_PICKUP_MAX_RADIUS, ITEM_PICKUP_WAIT_MS } from './config.js';
import { waitForPickup } from './harvestTargets.js';
import { verifiedGoto } from './playerNavigation.js';

const maxStacks = 8;

// A drop is a candidate, never proof of inventory. Another player may beat us to it.
export async function collectSupplies(bot, batch, stopped) {
  const start = bot.entity.position.clone();
  const candidates = Object.values(bot.entities).filter(e=>e.position &&
    start.distanceTo(e.position)<=ITEM_PICKUP_MAX_RADIUS && batch.matches(e.getDroppedItem?.()?.name))
    .sort((a,b)=>start.distanceTo(a.position)-start.distanceTo(b.position)).slice(0,maxStacks);
  for (const e of candidates) {
    if (stopped() || batch.satisfied()) return;
    if (bot.entities[e.id]!==e || start.distanceTo(e.position)>ITEM_PICKUP_MAX_RADIUS) continue;
    const before = batch.inventory();
    const p = e.position.floored();
    try {
      // Do not dig a passage to chase a loose item.
      await verifiedGoto(bot,new pf.goals.GoalNear(p.x,p.y,p.z,0),stopped,5000);
      await waitForPickup(batch,before,stopped,ITEM_PICKUP_WAIT_MS);
    } catch (error) {
      if (stopped()) return;
      console.debug('[supplies] skipped unreachable drop',e.id,error.message);
    }
  }
}
