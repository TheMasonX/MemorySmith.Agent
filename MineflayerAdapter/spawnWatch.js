// 'spawn' fires again after every death and dimension change, not only on first join.
export function watchSpawns(bot, onSpawn, onFirstSpawn) {
  let joined = false;
  bot.on('spawn', () => {
    onSpawn();
    if (joined) return;
    joined = true;
    onFirstSpawn();
  });
}
