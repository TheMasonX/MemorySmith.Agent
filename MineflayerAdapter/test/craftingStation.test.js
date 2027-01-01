import {test} from 'node:test';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
import {Vec3} from 'vec3';
import {logIds,placeTable} from '../craftingStation.js';

const require = createRequire(import.meta.url);
const registry = require('minecraft-data')('1.16.5');
const { Recipe } = require('prismarine-recipe')('1.16.5');

test('registry filters unavailable wood recipes',()=>{
  const ids = logIds({registry,recipesAll:(id)=>Recipe.find(id,null)});
  for (const species of ['birch','spruce']) assert.ok(ids.includes(registry.blocksByName[species+'_log'].id));
  assert.deepEqual(logIds({registry,recipesAll:()=>[]}),[]);
});

test('place a carried table on natural ground away from players',async()=>{
  let placed;
  const bot={
    entity:{position:new Vec3(0.5,4,0.5)},game:{gameMode:'survival'},
    players:{Alex:{entity:{position:new Vec3(2.5,4,0.5)}}},
    inventory:{items:()=>[{name:'crafting_table'}]},
    canSeeBlock:()=>true,
    blockAt:position=>({position,name:placed?.equals(position)?'crafting_table':position.y===3?'grass_block':'air'}),
    async equip(){},
    async placeBlock(base,face){placed=base.position.plus(face);}
  };
  await assert.rejects(placeTable(bot,()=>true),/interrupted/);
  assert.equal(placed,undefined);
  assert.equal((await placeTable(bot,()=>false)).name,'crafting_table');
  assert.deepEqual(placed,new Vec3(-2,4,0));
});

test('a shelter receipt expires and rejects changed walls or location',async()=>{
  const {matchesReceipt}=await import('../shelterReceipt.js');
  const feet=new Vec3(8,4,10);
  const bot={blockAt:()=>({name:'oak_planks'})};
  const record={at:Date.now(),feet:feet.toString(),walls:Array(8).fill('oak_planks'),roof:'oak_planks'};
  assert.equal(matchesReceipt(record,bot,feet),true);
  assert.equal(matchesReceipt(record,bot,feet.offset(1,0,0)),false);
  assert.equal(matchesReceipt({...record,at:Date.now()-3601000},bot,feet),false);
  record.walls[2]='glass';
  assert.equal(matchesReceipt(record,bot,feet),false);
});
