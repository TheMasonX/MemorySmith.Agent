import test from 'node:test';
import assert from 'node:assert/strict';
import { canHarvest } from '../harvestPolicy.js';

const point = (x, y, z) => ({ x, y, z, offset: (a, b, c) => point(x+a, y+b, z+c) });
const blocks = new Map();
const bot = {
  entity: { position: { floored: () => point(0, 4, 0) } },
  blockAt: ({x,y,z}) => {
    const name = blocks.get([x,y,z].join()) ?? 'air';
    return { name, boundingBox: name === 'air' ? 'empty' : 'block' };
  }
};

test('rejects a structural post and accepts a tree with a canopy', () => {
  const trunk = point(1, 4, 0);
  blocks.set('1,4,0', 'oak_log');
  assert.equal(canHarvest(bot, trunk), false);
  blocks.set('1,5,0', 'oak_leaves');
  assert.equal(canHarvest(bot, trunk), true);
  blocks.set('2,4,0', 'oak_planks');
  assert.equal(canHarvest(bot, trunk), false);
});

test('never removes the floor under the bot or a building', () => {
  blocks.set('0,3,0', 'grass_block');
  assert.equal(canHarvest(bot, point(0, 3, 0)), false);
  blocks.set('4,3,0', 'dirt');
  assert.equal(canHarvest(bot, point(4, 3, 0)), true);
  blocks.set('4,4,0', 'oak_planks');
  assert.equal(canHarvest(bot, point(4, 3, 0)), false);
});
