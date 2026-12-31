import { normalizeGameMode } from './gameModeState.js';

// Only engage unconditionally aggressive melee mobs in immediate reach.
// Neutral mobs, players, pets and explosive mobs are deliberately excluded.
const attackers = new Set(['slime', 'magma_cube', 'zombie', 'zombie_villager', 'husk', 'drowned', 'silverfish', 'endermite', 'vindicator']);

export function nearestThreat(bot) {
  if (normalizeGameMode(bot.game?.gameMode) !== 'survival' || !bot.entity || bot.health <= 0) return null;
  return bot.nearestEntity(e => e.type === 'mob' && attackers.has(e.name) &&
    e.isValid !== false && e.position.distanceTo(bot.entity.position) <= 3);
}

export function defendInReach(bot, log) {
  let nextAttack = 0;
  const defend = () => {
    const now = Date.now();
    if (now < nextAttack) return;
    nextAttack = now + 100;
    const target = nearestThreat(bot);
    if (!target) return;
    const eye = bot.entity.position.offset(0, bot.entity.eyeHeight ?? 1.62, 0);
    const direction = target.position.offset(0, target.height / 2, 0).minus(eye);
    const distance = direction.norm();
    if (distance > 0 && bot.world.raycast(eye, direction.normalize(), distance)) return;
    bot.attack(target);
    nextAttack = now + 350;
    log('debug', 'defense', 'repelled nearby mob', { name: target.name, hp: bot.health });
  };
  bot.on('physicsTick', defend);
  bot.once('end', () => bot.removeListener('physicsTick', defend));
}

const dangers = new Set([...attackers, 'creeper', 'skeleton', 'witch', 'spider', 'pillager', 'stray']);

// Choose an open patch away from the whole group. A single GoalInvert
// can flee from one mob straight towards the next.
export function retreatSites(bot) {
  const start = bot.entity.position;
  const mobs = Object.values(bot.entities).filter(e => e.type === 'mob' &&
    dangers.has(e.name) && e.isValid !== false && e.position.distanceTo(start) < 40);
  const clearance = p => Math.min(...mobs.map(e => p.distanceTo(e.position)));
  if (clearance(start) > 9) return [];
  const options = [];
  for (let i = 0; i < 16; i++) {
    const angle = i * Math.PI / 8;
    const direction = start.offset(Math.cos(angle)*22,0,Math.sin(angle)*22).floored();
    for (const y of [0,1,-1]) {
      const p = direction.offset(0,y,0);
      if (!['grass_block','dirt','stone'].includes(bot.blockAt(p.offset(0,-1,0))?.name) ||
          bot.blockAt(p)?.name !== 'air' || bot.blockAt(p.offset(0,1,0))?.name !== 'air') continue;
      const value = clearance(p) + Math.min(6, clearance(start.plus(p).scaled(0.5))) * 0.7;
      if (clearance(p) > 9) options.push({p,value});
    }
  }
  return options.sort((a,b)=>b.value-a.value).map(o=>o.p);
}

export async function retreat(bot, GoalNear, stopped) {
  for (const p of retreatSites(bot).slice(0,4)) {
    if (stopped()) return false;
    try {
      await bot.pathfinder.goto(new GoalNear(p.x,p.y,p.z,1));
      return true;
    } catch (e) {
      if (e.name !== 'NoPath') throw e;
    }
  }
  return false;
}
