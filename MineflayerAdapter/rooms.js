import { Vec3 } from 'vec3';

const horizontal = [new Vec3(1,0,0),new Vec3(-1,0,0),new Vec3(0,0,1),new Vec3(0,0,-1)];
const neighbors = [...horizontal,new Vec3(0,1,0),new Vec3(0,-1,0)];
const clear = new Set(['air','cave_air','torch','wall_torch']);
const dangerous = new Set(['zombie','zombie_villager','slime','skeleton','creeper','spider','cave_spider',
  'witch','pillager','vindicator','drowned','husk','stray','silverfish','magma_cube','blaze','enderman']);

function full(block) {
  return block?.boundingBox === 'block' && block.shapes?.some(box =>
    box[0] === 0 && box[1] === 0 && box[2] === 0 &&
    box[3] === 1 && box[4] === 1 && box[5] === 1);
}

function closedDoor(block) {
  return block?.name.endsWith('_door') && block.getProperties?.().open === false;
}

// Bound the air volume, including the space above head height. A roof by
// itself, an open doorway, a floor hole or an unloaded boundary is insufficient.
export function sealedRoom(bot, feet) {
  if (!full(bot.blockAt(feet.offset(0,-1,0))) ||
      !clear.has(bot.blockAt(feet)?.name) || !clear.has(bot.blockAt(feet.offset(0,1,0))?.name)) return false;
  let roof = false;
  for (let y=2; y<=5; y++) {
    if (full(bot.blockAt(feet.offset(0,y,0)))) { roof = true; break; }
  }
  if (!roof) return false;
  const queue = [feet];
  const seen = new Set([feet.toString()]);
  for (let i=0; i<queue.length; i++) {
    for (const side of neighbors) {
      const p = queue[i].plus(side);
      if (seen.has(p.toString())) continue;
      const block = bot.blockAt(p);
      if (full(block) || closedDoor(block)) continue;
      if (!clear.has(block?.name) || p.y < feet.y || p.y > feet.y+4 || queue.length >= 256) return false;
      seen.add(p.toString());
      queue.push(p);
    }
  }
  return !Object.values(bot.entities ?? {}).some(e => e.type === 'mob' && dangerous.has(e.name) &&
    seen.has(e.position.floored().toString()));
}

export function nearbyRooms(bot) {
  const ids = Object.values(bot.registry.blocksByName)
    .filter(b => b.name.endsWith('_door') && b.name !== 'iron_door').map(b => b.id);
  const rooms = [];
  if (!ids.length) return rooms;
  for (const door of bot.findBlocks({ matching:ids, maxDistance:12, count:12 })) {
    const block = bot.blockAt(door);
    if (!closedDoor(block) || block.getProperties().half !== 'lower') continue;
    for (const side of horizontal) {
      const inside = door.plus(side);
      const outside = door.minus(side);
      if (!clear.has(bot.blockAt(outside)?.name) || !full(bot.blockAt(outside.offset(0,-1,0)))) continue;
      if (sealedRoom(bot,inside)) rooms.push({door,inside,outside});
    }
  }
  return rooms.sort((a,b) => a.outside.distanceTo(bot.entity.position)-b.outside.distanceTo(bot.entity.position));
}

// Only operate a confirmed wooden entrance. Restore it even if navigation
// fails, but never close a door on a player in the threshold.
export async function enterNearbyRoom(bot, GoalBlock, stopped) {
  const goto = p => bot.pathfinder.goto(new GoalBlock(p.x,p.y,p.z));
  for (const {door,inside,outside} of nearbyRooms(bot).slice(0,2)) {
    if (stopped()) return false;
    try { await goto(outside); }
    catch (e) { if (e.name === 'NoPath') continue; throw e; }
    const entry = bot.blockAt(door);
    if (stopped() || !closedDoor(entry) || !sealedRoom(bot,inside)) continue;
    if (Object.values(bot.entities).some(e => e.type === 'mob' && dangerous.has(e.name) &&
        e.position.distanceTo(door) < 4)) continue;
    try {
      await bot.activateBlock(entry);
      await bot.waitForTicks(4);
      if (!stopped() && bot.blockAt(door)?.getProperties().open) await goto(inside);
    } finally {
      const current = bot.blockAt(door);
      const occupied = Object.values(bot.players).some(p => p.entity &&
        p.entity.position.distanceTo(door.offset(0.5,0,0.5)) < 0.85);
      if (!occupied && current?.name === entry.name && current.getProperties().open) {
        await bot.activateBlock(current);
        await bot.waitForTicks(4);
      }
    }
    if (sealedRoom(bot,bot.entity.position.floored())) return true;
  }
  return false;
}
