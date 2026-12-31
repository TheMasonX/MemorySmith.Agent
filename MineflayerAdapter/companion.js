import { clearInterval, setInterval } from 'node:timers';
import pathfinder from 'mineflayer-pathfinder';
const { goals } = pathfinder;

// Dynamic pathfinder goals run outside the command queue. A new movement
// action, lost target, stop request or disconnect must release the goal.
export function createCompanion(bot, movements) {
  let target;
  let timer;
  function stop() {
    if (!target && !timer) return;
    clearInterval(timer);
    timer = undefined;
    target = undefined;
    bot.pathfinder.setGoal(null);
  }
  function follow(username) {
    stop();
    const entity = bot.players[username]?.entity;
    if (!entity || entity === bot.entity) return false;
    bot.pathfinder.setMovements(movements(bot));
    bot.pathfinder.setGoal(new goals.GoalFollow(entity, 2), true);
    target = entity;
    return true;
  }
  function patrol(radius) {
    stop();
    const center = bot.entity.position.floored();
    const range = Math.min(12, Math.max(3, radius));
    let index = 0;
    const offsets = [[1, 0], [0, 1], [-1, 0], [0, -1]];
    bot.pathfinder.setMovements(movements(bot));
    const visit = () => {
      if (!bot.entity || bot.health < 10) return stop();
      for (let attempt = 0; attempt < offsets.length; attempt++) {
        const [dx, dz] = offsets[index++ % offsets.length];
        const point = center.offset(dx * range, 0, dz * range);
        if (bot.blockAt(point.offset(0, -1, 0))?.boundingBox !== 'block' ||
            bot.blockAt(point)?.name !== 'air' || bot.blockAt(point.offset(0, 1, 0))?.name !== 'air') continue;
        bot.pathfinder.setGoal(new goals.GoalNear(point.x, point.y, point.z, 1));
        return;
      }
      stop();
      bot.chat("I couldn't find a clear patrol route here.");
    };
    timer = setInterval(visit, 7000);
    visit();
  }
  bot.on('path_update', result => {
    if (target && (result.status === 'noPath' || result.status === 'timeout')) {
      stop();
      bot.chat("I can't find a route to follow you. Please come closer or show me a path.");
    }
  });
  bot.on('entityGone', entity => {
    if (target !== entity) return;
    stop();
    bot.chat("I've lost sight of you. Come closer and ask me to follow again.");
  });
  bot.on('death', stop);
  bot.once('end', stop);
  return { follow, patrol, stop };
}
