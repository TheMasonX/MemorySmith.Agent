import test from 'node:test';
import assert from 'node:assert/strict';
import { supplyCreativeBlock } from '../creativeSupply.js';

test('creative provision refuses survival, invalid names and occupied slots', async () => {
  for (const gameMode of [0, 'survival', 'adventure']) {
    assert.equal(await supplyCreativeBlock({game:{gameMode}}, 'oak_planks'), null);
  }
  const bot = {
    game:{gameMode:'creative'}, registry:{itemsByName:{oak_planks:{id:13}}},
    inventory:{items:()=>[],firstEmptyInventorySlot:()=>36,slots:{36:{name:'map'}}}
  };
  assert.equal(await supplyCreativeBlock(bot,'oak_planks'), null);
  assert.equal(await supplyCreativeBlock(bot,'oak_planks 55'), null);
  const existing = {name:'oak_planks', count:1};
  bot.inventory.items = () => [existing];
  assert.equal(await supplyCreativeBlock(bot,'oak_planks'), existing);
});
