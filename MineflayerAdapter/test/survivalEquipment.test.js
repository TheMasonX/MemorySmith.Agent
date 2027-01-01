import test from 'node:test';
import assert from 'node:assert/strict';
import { consumeFood, edibleFood, equipArmor, equipmentSummary, gearUp, wieldBestSword } from '../survivalEquipment.js';

test('eating re-wields the best sword afterwards', async()=>{
  const bread={name:'bread'}, sword={name:'iron_sword'};
  const calls=[];
  const bot={game:{gameMode:'survival'},food:12,heldItem:bread,
    inventory:{items:()=>[bread,sword]},
    equip:async (item,slot)=>{ calls.push([item.name,slot]); bot.heldItem=item; },
    consume:async()=>{ calls.push('consume'); bot.heldItem=null; }};
  assert.equal(await consumeFood(bot,()=>false),true);
  assert.deepEqual(calls,[['bread','hand'],'consume',['iron_sword','hand']]);
});

test('wieldBestSword prefers the higher tier and skips when already held', async()=>{
  const wooden={name:'wooden_sword'}, diamond={name:'diamond_sword'};
  const bot={heldItem:wooden,inventory:{items:()=>[wooden,diamond]},
    equip:async item=>{ bot.heldItem=item; }};
  assert.equal(await wieldBestSword(bot,()=>false),true);
  assert.equal(bot.heldItem,diamond);
  assert.equal(await wieldBestSword(bot,()=>false),false);
});

test('gearUp counts the sword wielded after armor', async()=>{
  const sword={name:'stone_sword'};
  const bot={heldItem:null,inventory:{slots:[],items:()=>[sword]},
    equip:async item=>{ bot.heldItem=item; }};
  assert.equal(await gearUp(bot,()=>false),1);
});

test('equipment summary reports when no sword is carried', ()=>{
  const bot={heldItem:{name:'oak_planks'},inventory:{slots:[],items:()=>[{name:'oak_planks'}]}};
  assert.match(equipmentSummary(bot),/Hand: oak_planks\. Offhand: empty\. Sword: none$/);
  bot.inventory.items=()=>[{name:'wooden_sword'}];
  assert.match(equipmentSummary(bot),/Sword: wooden_sword$/);
});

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
