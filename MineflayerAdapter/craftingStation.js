import { saveReceipt } from './shelterReceipt.js';
import { stationWall } from './shelterExit.js';
import { Vec3 } from 'vec3';

export function logIds(bot) {
  return Object.values(bot.registry.blocksByName).filter(block => {
    if (!block.name.endsWith('_log') || block.name.startsWith('stripped_')) return false;
    const planks = bot.registry.itemsByName[block.name.replace(/_log$/, '_planks')];
    const log = bot.registry.itemsByName[block.name];
    return planks && log && bot.recipesAll(planks.id,null,false).some(recipe =>
      recipe.delta.some(d => d.id === log.id && d.count < 0));
  }).map(b => b.id);
}

export function findTable(bot, radius) {
  const id = bot.registry.blocksByName.crafting_table?.id;
  return id == null || !bot.entity?.position ? null : bot.findBlock({ matching:id, maxDistance:radius });
}

export async function placeTable(bot, stopped) {
  const stack = bot.inventory.items().find(i => i.name === 'crafting_table');
  if (!stack || bot.game.gameMode !== 'survival') throw new Error('No crafting_table nearby or in inventory');
  const feet = bot.entity.position.floored();
  for (const [x,z] of [[2,0],[-2,0],[0,2],[0,-2],[1,0],[-1,0],[0,1],[0,-1]]) {
    const p = feet.offset(x,0,z);
    const base = bot.blockAt(p.offset(0,-1,0));
    if (!['grass_block','dirt','stone'].includes(base?.name) ||
        bot.blockAt(p)?.name !== 'air' || bot.blockAt(p.offset(0,1,0))?.name !== 'air' ||
        !bot.canSeeBlock(base) || Object.values(bot.players).some(player =>
          player.entity && player.entity.position.distanceTo(p.offset(0.5,0,0.5)) < 0.95)) continue;
    await bot.equip(stack,'hand');
    if (stopped() || bot.blockAt(p)?.name !== 'air') throw new Error('Station placement interrupted');
    await bot.placeBlock(base,new Vec3(0,1,0));
    const placed = bot.blockAt(p);
    if (placed?.name !== 'crafting_table') throw new Error('Crafting table placement not confirmed');
    return placed;
  }
  const wall = stationWall(bot);
  if (!wall || stopped()) throw new Error('No clear site for a crafting table');
  await bot.equip(stack,'hand');
  if (stopped() || !stationWall(bot)?.position.equals(wall.position)) throw new Error('Station placement interrupted');
  await bot.dig(bot.blockAt(wall.position));
  if (stopped() || bot.blockAt(wall.position)?.name !== 'air') throw new Error('Station placement interrupted');
  await bot.placeBlock(wall.reference,new Vec3(0,1,0));
  const placed = bot.blockAt(wall.position);
  if (placed?.name === 'crafting_table') saveReceipt(bot,feet,false);
  if (placed?.name !== 'crafting_table') throw new Error('Crafting table placement not confirmed');
  return placed;
}
