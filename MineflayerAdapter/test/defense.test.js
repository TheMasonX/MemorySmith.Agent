import test from 'node:test';
import assert from 'node:assert/strict';
import { nearestThreat } from '../defense.js';

test('defense excludes players, neutral mobs, distant threats and creative mode', () => {
  const mob = (name, distance, type = 'mob') => ({ name, type, position: { distanceTo: () => distance } });
  const slime = mob('slime', 2);
  const entities = [mob('zombie', 1, 'player'), mob('enderman', 1), mob('wolf', 1), mob('zombie', 5), slime];
  const bot = { health: 20, game: { gameMode: 0 }, entity: {}, nearestEntity: f => entities.find(f) };
  assert.equal(nearestThreat(bot), slime);
  bot.game.gameMode = 1;
  assert.equal(nearestThreat(bot), null);
});
