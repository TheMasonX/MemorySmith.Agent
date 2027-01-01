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

test('explicit player travel leaves an underground refuge intact without enough dirt', async()=>{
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
  await leaveShelter(bot,()=>false,new Set(['slime']),true);
  assert.deepEqual(dug,[]);
});

test('two dirt blocks and a soil cap permit an explicit escape attempt', async()=>{
  const feet=new Vec3(0,1,0);
  const bot={entity:{position:feet},game:{gameMode:'survival'},health:20,
    inventory:{items:()=>[{name:'dirt',count:2}]},
    blockAt:p=>({position:p,name:p.y===0?'bedrock':p.y>=4?'air':
      p.x===0 && p.z===0 && p.y<3?'air':'dirt'}),
    dig:async()=>{throw new Error('dig attempted');}};
  await assert.rejects(leaveShelter(bot,()=>false,new Set(),true),/dig attempted/);
});

test('choose another owned wall when the east side is blocked',async()=>{
  const feet = new Vec3(0,4,0);
  const dug = [];
  const bot = {
    entity:{position:feet}, game:{gameMode:'survival'}, health:20, entities:{},
    blockAt:position=>({position,name:position.x===2?'stone':
      Math.abs(position.x)+Math.abs(position.z)===1?'oak_planks':'air'}),
    dig:async block=>dug.push(block.position)
  };
  rememberExit(bot,feet,false);
  await leaveShelter(bot,()=>false,new Set());
  assert.deepEqual(dug,[feet.offset(0,1,1),feet.offset(0,0,1)]);
});

test('boxed shelter with stone at head height uses the owned wall as a stair',async()=>{
  const feet = new Vec3(87,4,108);
  const dug = [];
  const bot = {
    game:{gameMode:'survival'},health:20,entity:{position:feet},entities:{},
    blockAt(p) {
      const {x,y,z}=p.minus(feet);
      const south = z===2 && x===0;
      const name = south ? (y===1?'stone':'air') :
        (x===0 && z===1 && y>=2 || y>=3) ? 'air' :
          (Math.abs(x)+Math.abs(z)<=1 ? 'oak_planks':'dirt');
      return {name,position:p,boundingBox:name==='air'?'empty':'block'};
    },
    dig:async b=>dug.push(b.position)
  };
  rememberExit(bot,feet,false);
  await leaveShelter(bot,()=>false,new Set(),true);
  assert.deepEqual(dug,[feet.offset(0,2,0),feet.offset(0,1,1)]);
});
