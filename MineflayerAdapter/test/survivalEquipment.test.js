import test from 'node:test';
import assert from 'node:assert/strict';
import { consumeFood, edibleFood, equipArmor } from '../survivalEquipment.js';

test('eating excludes harmful items and confirms a survival consume', async()=>{
  const bread={name:'bread'};
  const calls=[];
  const bot={game:{gameMode:'survival'},food:12,inventory:{items:()=>[{name:'rotten_flesh'},bread]},
    equip:async item=>calls.push(item),consume:async()=>calls.push('consume')};
  assert.equal(edibleFood(bot.inventory.items()),bread);
  assert.equal(await consumeFood(bot,()=>false),true);
  assert.deepEqual(calls,[bread,'consume']);
  bot.food=20;
  assert.equal(await consumeFood(bot,()=>false),false);
  bot.food=12;
  await assert.rejects(consumeFood(bot,()=>true),/stopped/);
});

test('armor upgrades each slot without downgrading equipped gear', async()=>{
  const slots=[];
  slots[5]={name:'diamond_helmet'};
  const items=[{name:'iron_helmet'},{name:'leather_chestplate'},{name:'iron_chestplate'}];
  const bot={inventory:{slots,items:()=>items},equip:async(item,slot)=>{
    assert.equal(slot,'torso'); slots[6]=item;
  }};
  assert.equal(await equipArmor(bot,()=>false),1);
  assert.equal(slots[5].name,'diamond_helmet');
  assert.equal(slots[6].name,'iron_chestplate');
});
