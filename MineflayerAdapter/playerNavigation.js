import { fillStep } from './shelterExit.js';
import { Vec3 } from 'vec3';
import { setImmediate as yieldToEventLoop } from 'node:timers/promises';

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

// Mineflayer computes break times from the registry, tool, enchantments and effects.
// Leave normal pathfinding untouched. A separate search charges millisecond costs
// for digging so even a small saving beats a few extra walking steps.
export function rescueMovements(bot, base, origin) {
  const mode = Object.create(base);
  mode.canDig = true;
  mode.allowParkour = false;
  mode.digCost = 0; // apply actual time below, outside the plugin's 100-cost move limit
  const times = new Map();
  function time(block) {
    if (!block?.diggable || block.position.y < origin.y) return Infinity;
    if (!times.has(block.type)) {
      const tool = bot.pathfinder.bestHarvestTool(block);
      const ms = block.digTime(tool?.type ?? null,bot.game.gameMode==='creative',
        !!bot.entity.isInWater,!bot.entity.onGround,tool?.enchants ?? [],bot.entity.effects);
      times.set(block.type,ms);
    }
    return times.get(block.type);
  }
  mode.exclusionAreasBreak = [...(base.exclusionAreasBreak ?? []), b=>Number.isFinite(time(b)) ? 0 : 100];
  mode.getNeighbors = node => base.getNeighbors.call(mode,node).filter(next=>{
    if (next.distanceTo(origin)>20) return false;
    const ms = next.toBreak.reduce((sum,p)=>sum+time(bot.blockAt(p)),0);
    next.cost = ms + next.toBreak.length + 1;
    return Number.isFinite(ms);
  });
  return mode;
}

async function route(bot, mode, goal, stopped, radius) {
  const search = bot.pathfinder.getPathFromTo(mode,bot.entity.position,goal,
    {timeout:1500,tickTimeout:35,searchRadius:radius,optimizePath:false});
  let path = search.next().value.result;
  while (path.status==='partial' && !stopped()) {
    await yieldToEventLoop();
    path = search.next().value.result;
  }
  if (stopped()) throw new Error('Navigation stopped');
  return path;
}

export async function escapeTo(bot, movements, goals, stopped) {
  if (!goals.length || stopped()) return false;
  const origin = bot.entity.position.floored();
  const mode = rescueMovements(bot,movements,origin);
  const any = {isEnd:n=>goals.some(g=>g.isEnd(n)), heuristic:()=>0};
  const path = await route(bot,mode,any,stopped,-1);
  if (path.status!=='success' || !path.path.length) return false;
  const approved = new Map(path.path.flatMap(n=>n.toBreak).map(p=>[p.toString(),bot.blockAt(p)?.type]));
  // Restrict replanning to the specific openings we priced. Never tunnel indefinitely.
  if (approved.size>8) return false;
  mode.exclusionAreasBreak.push(b=>approved.get(b.position.toString())===b.type ? 0 : 100);
  const goal = goals.find(g=>g.isEnd(path.path.at(-1)));
  if (!goal || stopped()) return false;
  bot.pathfinder.setMovements(mode);
  try {
    await verifiedGoto(bot,goal,stopped,60000+path.cost);
    return true;
  } finally {
    bot.pathfinder.setMovements(movements);
  }
}

// Gathering, crafting and placement routes get the same last resort as rendezvous.
export async function gotoOrEscape(bot, movements, goal, stopped) {
  try {
    await verifiedGoto(bot,goal,stopped);
  } catch (err) {
    if (stopped() || err.name!=='NoPath') throw err;
    const start = bot.entity.position.floored();
    const distance = goal.heuristic?.(start);
    // For distant goals find a local way out first, then resume ordinary routing.
    if (distance > 16) {
      const progress = Object.create(goal);
      progress.isEnd = n=>goal.heuristic(n)<=distance-8 && walkable(bot,n);
      if (!await escapeTo(bot,movements,[progress],stopped)) throw err;
      await verifiedGoto(bot,goal,stopped);
    } else if (!await escapeTo(bot,movements,[goal],stopped)) throw err;
  }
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
    throw Object.assign(new Error('Pathfinder returned before reaching the waypoint'),{name:'NoPath'});
}

// A single-cell open shaft can be climbed without breaking surrounding walls.
export function shaftSteps(bot, feet) {
  const sides = [[1,0],[-1,0],[0,1],[0,-1]];
  for (let h=0; h<=4; h++) {
    if (bot.blockAt(feet.offset(0,h,0))?.name !== 'air') return 0;
    if (sides.some(([x,z])=>bot.blockAt(feet.offset(x,h,z))?.boundingBox !== 'block')) {
      if (h < 2 || !sides.some(([x,z])=>walkable(bot,feet.offset(x,h,z)))) return 0;
      for (let y=h+1;y<=h+2;y++) if (bot.blockAt(feet.offset(0,y,0))?.name !== 'air') return 0;
      return h-1;
    }
  }
  return 0;
}

export async function navigatePlayer(bot, target, movements, GoalNear, stopped, meetPlayer) {
  bot.pathfinder.setMovements(movements);
  for (let step=0;step<24;step++) {
    if (stopped()) throw new Error('Navigation stopped');
    const live = meetPlayer && bot.players[meetPlayer]?.entity?.position;
    if (live) target = live.floored();
    const start = bot.entity.position.floored();
    const horizontal = Math.hypot(start.x-target.x,start.z-target.z);
    if (horizontal <= 2 && walkable(bot,start) &&
        (Math.abs(start.y-target.y)<=1 || !walkable(bot,target))) {
      if (meetPlayer && !live) throw new Error('At your last location but I cannot see you');
      return 'near';
    }
    const final = horizontal <= 12;
    const goals = localCandidates(bot,target,final).filter(p=>!p.equals(start)).slice(0,6)
      .map(p=>new GoalNear(p.x,p.y,p.z,final ? 0 : 1));
    let advanced = false;
    for (const goal of goals) {
      const path = await route(bot,movements,goal,stopped,16);
      if (path.status!=='success' || !path.path.length) continue;
      await verifiedGoto(bot,goal,stopped,60000);
      advanced = true;
      break;
    }
    if (advanced) continue;
    const steps = shaftSteps(bot,start);
    if (steps && bot.inventory.items().filter(i=>i.name==='dirt').reduce((n,i)=>n+i.count,0)>=steps) {
      for (let j=0;j<steps;j++) await fillStep(bot,start.offset(0,j,0),()=>{
        if (stopped()) throw new Error('Navigation stopped');
      });
      continue;
    }
    if (!await escapeTo(bot,movements,goals,stopped))
      throw new Error('No reachable local waypoint toward the player');
  }
  throw new Error('Navigation exceeded the waypoint limit');
}
