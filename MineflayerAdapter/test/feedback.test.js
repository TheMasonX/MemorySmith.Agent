import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { gearUp, equipmentSummary } from '../survivalEquipment.js';
import { EventEmitter } from 'node:events';
import pf from 'mineflayer-pathfinder';
const { pathfinder, goals } = pf;
import registry from 'prismarine-registry';
import blocks from 'prismarine-block';
import { createMovements } from '../movements.js';
import { escapeTo, gotoOrEscape } from '../playerNavigation.js';
import { harvestBatch, waitForPickup } from '../harvestTargets.js';

test('best sword is held, not confused with worn armor',async()=>{
  const items=['iron_sword','netherite_sword','diamond_helmet'].map(name=>({name}));
  const bot={inventory:{slots:[],items:()=>items},equip:async(item,slot)=>{
    if (slot==='hand') bot.heldItem=item;
    else bot.inventory.slots[5]=item;
  }};
  assert.equal(await gearUp(bot,()=>false),2);
  assert.equal(equipmentSummary(bot),'Worn: diamond_helmet. Hand: netherite_sword. Offhand: empty. Sword: iron_sword');
});

test('batch reacts to external gains and losses, unrelated items do not count',async()=>{
  const stack={name:'dirt',count:3};
  const bot={inventory:{items:()=>[stack,{name:'stone',count:32}]}};
  const batch=harvestBatch(bot,'dirt',3);
  stack.count=5;
  assert.equal(batch.satisfied(),false);
  stack.count=1;
  assert.equal(batch.satisfied(),false);
  const pickup=waitForPickup(batch,1,()=>false,500);
  stack.count=6;
  assert.equal(await pickup,true);
  assert.equal(batch.satisfied(),true);
});

// Exercise the real 1.16.5 registry, tool timings, movements and A* search.
function trapped(east,west,tool) {
  const data=registry('1.16.5');
  const Block=blocks(data);
  const bot=Object.assign(new EventEmitter(),{
    version:'1.16.5',registry:data,entities:{},game:{gameMode:'survival'},
    inventory:{items:()=>tool?[{type:data.itemsByName[tool].id}]:[]},
    entity:{position:new Vec3(0,4,0),effects:{},onGround:true},
    blockAt(p) {
      const name=p.y<4?'bedrock':p.y>6?'air':Math.abs(p.x)+Math.abs(p.z)!==1?'air':
        p.x===1?east:p.x===-1?west:'bedrock';
      const block=Block.fromStateId(data.blocksByName[name].defaultState,0);
      block.position=p;
      return block;
    }
  });
  pathfinder(bot);
  bot.pathfinder.setMovements=mode=>{bot.mode=mode;};
  bot.pathfinder.goto=async goal=>{
    const search=bot.pathfinder.getPathFromTo(bot.mode,bot.entity.position,goal,{optimizePath:false});
    let path;
    do {path=search.next().value.result;} while(path.status==='partial');
    assert.equal(path.status,'success');
    bot.broken=path.path.flatMap(n=>n.toBreak).map(p=>bot.blockAt(p).name);
    bot.entity.position=new Vec3(goal.x,goal.y,goal.z);
  };
  return bot;
}

for (const [east,west,tool,expected] of [
  ['dark_oak_planks','bedrock',null,'dark_oak_planks'],
  ['stone','dirt',null,'dirt'],
  ['stone','dirt','diamond_pickaxe','stone'],
  ['bedrock','bedrock',null,null],
  ['lava','bedrock',null,null],
  ['glass','obsidian',null,'glass'],
  ['obsidian','bedrock',null,'obsidian']
]) test('escape through '+east+' or '+west+' with '+(tool??'bare hands'),async()=>{
  const bot=trapped(east,west,tool);
  const ok=await escapeTo(bot,createMovements(bot),[new goals.GoalNear(5,4,0,1)],()=>false);
  assert.equal(ok,!!expected);
  if(expected) assert.deepEqual(bot.broken,[expected,expected]);
  else assert.equal(bot.broken,undefined);
});

test('empty normal path retries with a general escape, then restores movement policy',async()=>{
  const bot=trapped('bricks','bedrock');
  const normal=createMovements(bot);
  const go=bot.pathfinder.goto;
  bot.pathfinder.goto=async goal=>{ if (bot.mode?.canDig) await go(goal); };
  await gotoOrEscape(bot,normal,new goals.GoalNear(6,4,0,1),()=>false);
  assert.deepEqual(bot.broken,['bricks','bricks']);
  assert.equal(bot.mode,normal);
  assert.equal(normal.canDig,false);
});
