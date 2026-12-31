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
