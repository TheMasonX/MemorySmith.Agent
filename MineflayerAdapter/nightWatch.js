import { Vec3 } from 'vec3';
import { sealedRoom } from './rooms.js';
import { rememberExit } from './shelterExit.js';

const sides = [new Vec3(0,0,-1),new Vec3(1,0,0),new Vec3(0,0,1),new Vec3(-1,0,0)];

// Coarse sky phase only. Never send the game clock or a countdown to the planner.
export function skyPhase(ticks) {
  if (!Number.isFinite(ticks) || ticks < 0 || ticks >= 24000) return 'unknown';
  if (ticks < 2000) return 'morning';
  if (ticks < 11000) return 'day';
  if (ticks < 13000) return 'dusk';
  if (ticks < 23000) return 'night';
  return 'dawn';
}

export function enclosed(bot, feet) {
  const solid = p => {
    const block = bot.blockAt(p);
    return block?.boundingBox === 'block' && block.shapes?.some(box =>
      box[0] === 0 && box[1] === 0 && box[2] === 0 &&
      box[3] === 1 && box[4] === 1 && box[5] === 1);
  };
  return Boolean(solid(feet.offset(0,-1,0)) && solid(feet.offset(0,2,0)) &&
    sides.every(side => solid(feet.plus(side)) && solid(feet.plus(side).offset(0,1,0))));
}

export function nightObservations(bot) {
  if (!bot.entity?.position || !bot.game?.dimension) return {};
  const feet = bot.entity.position.floored();
  return {
    timeOfDay: bot.game.dimension === 'overworld' ? skyPhase(bot.time?.timeOfDay) : 'unknown',
    inShelter: enclosed(bot, feet) || sealedRoom(bot, feet)
  };
}

const supplies = ['dirt','cobblestone','oak_planks','birch_planks','spruce_planks'];
const air = new Set(['air','cave_air']);

// Same footprint as the emergency-shelter wiki blueprint. Keep both body
// cells free and build the roof against the top of the north wall.
export function shelterCells(feet) {
  const cells = [];
  for (const y of [0,1]) for (const side of sides)
    cells.push(feet.plus(side).offset(0,y,0));
  cells.push(feet.offset(0,2,-1), feet.offset(0,2,0));
  return cells;
}

export function canBuildHere(bot, feet) {
  const ground = [feet,...sides.map(side => feet.plus(side))];
  if (!ground.every(p => ['grass_block','dirt','stone'].includes(bot.blockAt(p.offset(0,-1,0))?.name))) return false;
  if (Object.values(bot.players).some(p => p.entity && p.entity !== bot.entity &&
      p.entity.position.distanceTo(feet.offset(0.5,0,0.5)) < 2.5)) return false;
  return shelterCells(feet).every(p => air.has(bot.blockAt(p)?.name));
}

export async function buildShelter(bot, stopped) {
  const feet = bot.entity.position.floored();
  if (bot.game.gameMode !== 'survival' || !bot.entity.onGround ||
      bot.entity.position.distanceTo(feet.offset(0.5,0,0.5)) > 0.19)
    throw new Error('Need a centered survival player standing on solid ground');
  if (enclosed(bot, feet)) return;
  const cells = shelterCells(feet);
  if (!canBuildHere(bot, feet)) throw new Error('Need a clear shelter site away from players');
  const available = () => bot.inventory.items().filter(i => supplies.includes(i.name));
  if (available().reduce((n,i) => n+i.count,0) < cells.length) throw new Error('Need ten building blocks');
  const check = () => {
    if (stopped() || bot.health <= 0 || bot.game.gameMode !== 'survival' ||
        bot.entity.position.distanceTo(feet.offset(0.5,0,0.5)) > 0.19)
      throw new Error('Shelter construction interrupted');
  };
  for (const pos of cells) {
    check();
    const item = available()[0];
    if (!item) throw new Error('Out of shelter material');
    if (bot.heldItem?.name !== item.name) await bot.equip(item,'hand');
    check();
    if (!air.has(bot.blockAt(pos)?.name)) throw new Error('Shelter cell obstructed');
    const face = pos.equals(cells.at(-1)) ? new Vec3(0,0,1) : new Vec3(0,1,0);
    const ref = bot.blockAt(pos.minus(face));
    if (ref?.boundingBox !== 'block') throw new Error('Shelter support missing');
    await bot.placeBlock(ref,face);
    if (bot.blockAt(pos)?.name !== item.name) throw new Error('Shelter placement not confirmed');
  }
  check();
  if (!enclosed(bot,feet)) throw new Error('Shelter is not sealed');
  rememberExit(bot,feet,false);
}

export async function seekShelter(bot, stopped, GoalBlock) {
  const start = bot.entity.position.floored();
  if (enclosed(bot,start)) return;
  if (bot.game.gameMode !== 'survival') throw new Error('Shelter requires survival');
  const sites = [];
  for (let x=-5; x<=5; x++) for (let z=-5; z<=5; z++) {
    for (const y of [0,1,-1]) {
      const p = start.offset(x,y,z);
      if (canBuildHere(bot,p)) sites.push(p);
    }
  }
  sites.sort((a,b) => a.distanceTo(start)-b.distanceTo(start));
  for (const p of sites.slice(0,6)) {
    if (stopped()) return;
    try {
      await bot.pathfinder.goto(new GoalBlock(p.x,p.y,p.z));
    } catch (e) {
      if (e.name === 'NoPath') continue;
      throw e;
    }
    await bot.waitForTicks(3);
    if (bot.entity.position.distanceTo(p.offset(0.5,0,0.5)) <= 0.19)
      return buildShelter(bot,stopped);
  }
  throw new Error('No reachable clear shelter site nearby');
}

const soil = new Set(['grass_block','dirt']);
const foundation = new Set(['stone','dirt','bedrock','grass_block']);
const blockedCaps = new WeakMap();
const capRetryDelayMs = 60000;

function capBlocked(bot, position) {
  return (blockedCaps.get(bot)?.get(position.toString()) ?? 0) > Date.now();
}

function deferCap(bot, position) {
  if (!blockedCaps.has(bot)) blockedCaps.set(bot,new Map());
  const blocked = blockedCaps.get(bot);
  const now = Date.now();
  for (const [key,until] of blocked) if (until <= now) blocked.delete(key);
  blocked.set(position.toString(),now+capRetryDelayMs);
}

// A deliberately short descent. Check every landing, wall and the final
// floor before breaking ground. Never open a shaft in unknown terrain.
export function safeDescent(bot, start) {
  if (bot.game?.gameMode !== 'survival' || bot.game.dimension !== 'overworld') return false;
  if (capBlocked(bot,start.offset(0,-1,0))) return false;
  if (Object.values(bot.players).some(p => p.entity && p.entity !== bot.entity &&
      p.entity.position.distanceTo(start) < 5)) return false;
  if (bot.blockAt(start.offset(0,-1,0))?.name !== 'grass_block') return false;
  if (!foundation.has(bot.blockAt(start.offset(0,-4,0))?.name)) return false;
  for (let depth=1; depth<=3; depth++) {
    const level = start.offset(0,-depth,0);
    if (!soil.has(bot.blockAt(level)?.name) ||
        !sides.every(side => soil.has(bot.blockAt(level.plus(side))?.name))) return false;
  }
  return sides.every(side => air.has(bot.blockAt(start.plus(side))?.name));
}

export async function digRefuge(bot, stopped) {
  const start = bot.entity.position.floored();
  if (!safeDescent(bot,start)) throw new Error('No safe soil column');
  const check = feet => {
    if (stopped() || bot.health <= 0 || bot.game.gameMode !== 'survival' ||
        !bot.entity.onGround || !bot.entity.position.floored().equals(feet))
      throw new Error('Refuge descent interrupted');
  };
  for (let depth=1; depth<=3; depth++) {
    const landing = start.offset(0,-depth,0);
    check(landing.offset(0,1,0));
    const block = bot.blockAt(landing);
    if (!soil.has(block?.name) || !foundation.has(bot.blockAt(landing.offset(0,-1,0))?.name) ||
        !sides.every(side => soil.has(bot.blockAt(landing.plus(side))?.name)))
      throw new Error('Unsafe refuge landing');
    await bot.dig(block);
    for (let tick=0; tick<30; tick++) {
      await bot.waitForTicks(1);
      if (stopped() || bot.health <= 0) throw new Error("Refuge descent interrupted");
      if (bot.entity.onGround && bot.entity.position.floored().equals(landing)) break;
    }
    check(landing);
  }
  await bot.waitForTicks(12);
  await repairRefuge(bot,stopped);
}

// Resume only inside a narrow soil pocket with natural support and a clear cap.
export function refugePlan(bot) {
  const feet = bot.entity.position.floored();
  if (capBlocked(bot,feet.offset(0,2,0))) return null;
  if (!foundation.has(bot.blockAt(feet.offset(0,-1,0))?.name) ||
      !air.has(bot.blockAt(feet.offset(0,2,0))?.name)) return null;
  const walls = [];
  const supports = [];
  for (const side of sides) {
    const base = feet.plus(side);
    if (!foundation.has(bot.blockAt(base.offset(0,-1,0))?.name)) return null;
    for (const y of [0,1]) {
      const p = base.offset(0,y,0);
      const name = bot.blockAt(p)?.name;
      if (air.has(name)) walls.push(p);
      else if (!soil.has(name)) return null;
    }
    if (soil.has(bot.blockAt(base.offset(0,2,0))?.name)) supports.push(side);
  }
  if (!supports.length || walls.length > 2) return null;
  const dirt = bot.inventory.items().filter(i=>i.name==="dirt").reduce((n,i)=>n+i.count,0);
  return dirt >= walls.length+1 ? {feet,walls,support:supports[0],supports} : null;
}

export async function repairRefuge(bot,stopped) {
  const plan = refugePlan(bot);
  if (!plan) throw new Error("No repairable soil pocket");
  const {feet,walls,supports} = plan;
  const check = () => {
    if (stopped() || bot.health <= 0 || bot.game.gameMode !== "survival" ||
        !bot.entity.position.floored().equals(feet)) throw new Error("Refuge repair interrupted");
  };
  check();
  const dirt = bot.inventory.items().find(i => i.name === 'dirt');
  if (!dirt) throw new Error('No dirt collected to seal refuge');
  await bot.equip(dirt,'hand');
  for (const p of walls) {
    check();
    if (!air.has(bot.blockAt(p)?.name)) throw new Error("Wall changed");
    await bot.placeBlock(bot.blockAt(p.offset(0,-1,0)),new Vec3(0,1,0));
  }
  check();
  const cap = feet.offset(0,2,0);
  if (!air.has(bot.blockAt(cap)?.name)) throw new Error('Roof obstructed');
  let placed = false;
  let lastError;
  for (const side of supports) {
    check();
    const support = bot.blockAt(cap.plus(side));
    if (!soil.has(support?.name)) continue;
    try {
      await bot.placeBlock(support,side.scaled(-1));
    } catch (err) {
      if (stopped()) throw err;
      lastError = err;
    }
    if (bot.blockAt(cap)?.name === 'dirt') {
      placed = true;
      break;
    }
  }
  if (!placed) {
    deferCap(bot,cap);
    throw new Error('Roof placement was rejected; trying another shelter site' +
      (lastError ? ` (${lastError.message})` : ''));
  }
  if (!enclosed(bot,feet)) throw new Error('Refuge not sealed');
  rememberExit(bot,feet,true);
}
