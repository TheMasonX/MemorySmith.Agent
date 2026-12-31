import pathfinder from 'mineflayer-pathfinder';
const { goals } = pathfinder;

// Dynamic pathfinder goals run outside the command queue. A new movement
// action, lost target, stop request or disconnect must release the goal.
export function createCompanion(bot, movements) {
  let target;
  function stop() {
    if (!target) return;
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
  bot.on('entityGone', entity => { if (target === entity) stop(); });
  bot.on('death', stop);
  bot.once('end', stop);
  return { follow, stop };
}
