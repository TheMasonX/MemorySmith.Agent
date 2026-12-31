import { EventEmitter } from 'node:events';
import test from 'node:test';
import assert from 'node:assert/strict';
import { createCompanion } from '../companion.js';

test('follow tracks the live entity until departure or stop', () => {
  const bot = new EventEmitter();
  bot.chat = () => {};
  const entity = {position: { x: 1, y: 2, z: 3 }};
  bot.players = { Alex: {entity} };
  const changes = [];
  bot.pathfinder = {setMovements() {}, setGoal: (...args) => changes.push(args)};
  const companion = createCompanion(bot, () => ({}));
  assert.equal(companion.follow('missing'), false);
  assert.equal(companion.follow('Alex'), true);
  assert.equal(changes[0][0].entity, entity);
  assert.equal(changes[0][1], true);
  bot.emit('entityGone', {});
  assert.equal(changes.length, 1);
  bot.emit('entityGone', entity);
  assert.deepEqual(changes.pop(), [null]);
  companion.follow('Alex');
  companion.stop();
  assert.deepEqual(changes.pop(), [null]);
});

test('a failed follow route stops and tells the player', () => {
  const bot = new EventEmitter();
  const messages = [];
  const goals = [];
  bot.chat = message => messages.push(message);
  bot.players = { Alex: {entity:{position:{x:1,y:2,z:3}}} };
  bot.pathfinder = {setMovements() {}, setGoal: goal => goals.push(goal)};
  const companion = createCompanion(bot, () => ({}));
  companion.follow('Alex');
  bot.emit('path_update', {status:'noPath'});
  assert.equal(goals.at(-1), null);
  assert.match(messages[0], /route/);
});
