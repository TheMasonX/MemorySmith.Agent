import test from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { setTimeout as delay } from 'node:timers/promises';
import { watchInventory } from '../inventorySync.js';

test('inventory changes publish once per burst and stop on disconnect', async () => {
  const player = new EventEmitter();
  player.inventory = new EventEmitter();
  const snapshots = [];
  watchInventory(player, current => snapshots.push(current), 1);
  player.inventory.emit('updateSlot');
  player.inventory.emit('updateSlot');
  await delay(15);
  assert.deepEqual(snapshots, [player]);
  player.inventory.emit('updateSlot');
  player.emit('end');
  await delay(15);
  assert.equal(snapshots.length, 1);
  assert.equal(player.inventory.listenerCount('updateSlot'), 0);
});

test('continuous slot updates cannot postpone inventory publication', t => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const player = new EventEmitter();
  player.inventory = new EventEmitter();
  let published = 0;
  watchInventory(player, actual => { assert.equal(actual, player); published++; });
  for (let i = 0; i < 10; i++) {
    player.inventory.emit('updateSlot');
    t.mock.timers.tick(20);
  }
  assert.equal(published, 2);
  player.inventory.emit('updateSlot');
  player.emit('end');
  t.mock.timers.tick(100);
  assert.equal(published, 2);
  assert.equal(player.inventory.listenerCount('updateSlot'), 0);
});
