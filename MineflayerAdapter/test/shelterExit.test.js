import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { leaveShelter, rememberExit } from '../shelterExit.js';

test('only open owned wall cells, stop on danger or changed blocks', async()=>{
  const feet = new Vec3(0,4,0);
  const dug = [];
  let name = 'dirt';
  const bot = {
    entity:{ position:feet }, game:{gameMode:'survival'}, health:20, entities:{},
    blockAt:position=>({position,name:position.x===1?name:'air'}),
    dig:async b=>dug.push(b.position)
  };
  const leave = ()=>leaveShelter(bot,()=>false,new Set(['slime']));
  await leave();
  assert.equal(dug.length,0);
  rememberExit(bot,feet,false);
  bot.entities.enemy = { type:'mob',name:'slime',position:feet.offset(4,0,0) };
  await assert.rejects(leave,/Hostile/);
  delete bot.entities.enemy;
  name = 'glass';
  await assert.rejects(leave,/changed/);
  assert.equal(dug.length,0);
  name = 'dirt';
  await leave();
  await leave();
  assert.deepEqual(dug,[feet.offset(1,1,0),feet.offset(1,0,0)]);
});

test('explicit player travel can open a changed natural cap despite nearby mobs', async()=>{
  const feet = new Vec3(0,1,0);
  const dug = [];
  const bot = {
    entity:{position:feet}, game:{gameMode:'survival'}, health:4,
    entities:{slime:{type:'mob',name:'slime',position:feet.offset(2,0,0)}},
    inventory:{items:()=>[]},
    blockAt:p=>({position:p,name:p.y===3?'grass_block':'dirt',boundingBox:'block'}),
    dig:async b=>dug.push(b.position)
  };
  rememberExit(bot,feet,true);
  bot.blockAt=p=>({position:p,name:p.y===3?'grass_block':'air',boundingBox:'empty'});
  await assert.rejects(leaveShelter(bot,()=>false,new Set(['slime']),true),/three dirt/);
  assert.deepEqual(dug,[feet.offset(0,2,0)]);
});
