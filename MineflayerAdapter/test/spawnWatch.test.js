import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { watchSpawns } from '../spawnWatch.js';

test('reports every respawn but runs first-join setup once', () => {
  const bot = new EventEmitter();
  let spawns = 0;
  let setups = 0;
  watchSpawns(bot, () => spawns++, () => setups++);

  bot.emit('spawn');
  bot.emit('spawn');

  assert.equal(spawns, 2);
  assert.equal(setups, 1);
});
