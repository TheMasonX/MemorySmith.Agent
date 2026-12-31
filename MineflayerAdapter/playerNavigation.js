import { Vec3 } from 'vec3';
import { setImmediate as yieldToEventLoop } from 'node:timers/promises';

const natural = new Set(['dirt','grass_block','stone','cobblestone','andesite','granite','diorite']);
const hazards = new Set(['water','lava','sand','red_sand','gravel','suspicious_sand','suspicious_gravel']);

export function walkable(bot, p) {
  const floor = bot.blockAt(p.offset(0,-1,0));
  const feet = bot.blockAt(p);
  const head = bot.blockAt(p.offset(0,1,0));
  return floor?.boundingBox === 'block' && !hazards.has(floor.name) &&
    feet?.boundingBox === 'empty' && head?.boundingBox === 'empty' &&
    !hazards.has(feet.name) && !hazards.has(head.name);
}

// Search only loaded terrain near a local waypoint. A flying player's Y
// coordinate is a hint, and need not be a standable destination.
export function localCandidates(bot, target, final) {
  const start = bot.entity.position.floored();
  const dx = target.x-start.x, dz = target.z-start.z;
  const length = Math.hypot(dx,dz);
  const center = final ? target : new Vec3(
    Math.round(start.x+dx/length*8),start.y,Math.round(start.z+dz/length*8));
  const candidates = [];
  for (let x=-2;x<=2;x++) for (let z=-2;z<=2;z++) for (let y=-8;y<=8;y++) {
    const p = new Vec3(center.x+x, (final ? start.y : center.y)+y, center.z+z);
    if (!walkable(bot,p)) continue;
    const score = final ? Math.hypot(p.x-target.x,p.z-target.z)*3 + Math.abs(p.y-start.y) :
      p.distanceTo(center) + Math.abs(p.y-start.y)*0.4;
    candidates.push({p,score});
  }
  return candidates.sort((a,b)=>a.score-b.score).map(c=>c.p);
}

// Allow a short passage through natural stone or soil only when ordinary
// navigation fails. Never break footing, structures, or hazard-adjacent blocks.
export function rescueMovements(bot, base) {
  const m = Object.create(base);
  m.canDig = true;
  m.blocksCantBreak = new Set(Object.values(bot.registry.blocksByName)
    .filter(b=>!natural.has(b.name)).map(b=>b.id));
  m.exclusionAreasBreak = [...(base.exclusionAreasBreak ?? []), block => {
    if (!natural.has(block.name) || block.position.y < Math.floor(bot.entity.position.y)) return 100;
    for (const d of [new Vec3(0,1,0),new Vec3(0,-1,0),new Vec3(1,0,0),
      new Vec3(-1,0,0),new Vec3(0,0,1),new Vec3(0,0,-1)]) {
      const near = bot.blockAt(block.position.plus(d));
      if (!near || hazards.has(near.name)) return 100;
    }
    return 0;
  }];
  return m;
}

export async function verifiedGoto(bot, goal, stopped, timeoutMs = 120000) {
  if (stopped()) throw new Error('Navigation stopped');
  let timer;
  try {
    const timeout = new Promise((_, reject) => {
      timer = setTimeout(() => {
        reject(new Error('Navigation timed out'));
        bot.pathfinder.setGoal(null);
      }, timeoutMs);
    });
    await Promise.race([bot.pathfinder.goto(goal), timeout]);
  } finally {
    clearTimeout(timer);
  }
  if (stopped()) throw new Error('Navigation stopped');
  if (!goal.isEnd(bot.entity.position.floored()))
    throw new Error('Pathfinder returned before reaching the waypoint');
}

export async function navigatePlayer(bot, target, movements, GoalNear, stopped) {
  const rescue = rescueMovements(bot,movements);
  for (let step=0;step<24;step++) {
    if (stopped()) throw new Error('Navigation stopped');
    const start = bot.entity.position.floored();
    const horizontal = Math.hypot(start.x-target.x,start.z-target.z);
    if (horizontal <= 2 && walkable(bot,start)) return;
    const final = horizontal <= 12;
    const candidates = localCandidates(bot,target,final);
    let advanced = false;
    for (const p of candidates.slice(0,6)) {
      if (p.distanceTo(start) < 2) continue;
      for (const mode of [movements,rescue]) {
        if (stopped()) throw new Error('Navigation stopped');
        const goal = new GoalNear(p.x,p.y,p.z,1);
        bot.pathfinder.setMovements(mode);
        const search = bot.pathfinder.getPathFromTo(mode,bot.entity.position,goal,
          {timeout:1200,tickTimeout:40,searchRadius:16});
        let path = search.next().value.result;
        while (path.status === 'partial' && !stopped()) {
          await yieldToEventLoop();
          path = search.next().value.result;
        }
        if (path.status !== 'success' || !path.path.length) continue;
        if (mode === rescue && path.path.reduce((n,node)=>n+(node.toBreak?.length ?? 0),0)>3) continue;
        await verifiedGoto(bot,goal,stopped,60000);
        if (bot.entity.position.floored().distanceTo(start) < 1) throw new Error('Navigation made no progress');
        advanced = true;
        break;
      }
      if (advanced) break;
    }
    if (!advanced) throw new Error('No reachable local waypoint toward the player');
  }
  throw new Error('Navigation exceeded the waypoint limit');
}
