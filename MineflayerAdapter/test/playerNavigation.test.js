import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { walkable, localCandidates, verifiedGoto, navigatePlayer } from '../playerNavigation.js';

function fixture() {
  return {entity:{position:new Vec3(0.5,4,0.5)},registry:{blocksByName:{}},
    blockAt:p=>({name:p.y===3?'grass_block':'air',boundingBox:p.y===3?'block':'empty'})};
}

test('flying targets use a nearby walkable floor',()=>{
  const bot=fixture();
  assert.equal(walkable(bot,new Vec3(0,4,0)),true);
  const points=localCandidates(bot,new Vec3(80,20,90),false);
  assert.ok(points.length);
  assert.ok(points.every(p=>p.y===4 && p.distanceTo(bot.entity.position)<12));
});

test('an empty path resolution is not arrival',async()=>{
  const bot=fixture();
  bot.pathfinder={goto:async()=>{}};
  await assert.rejects(verifiedGoto(bot,{isEnd:()=>false},()=>false),/before reaching/);
});

test('a stalled waypoint is stopped after its deadline',async()=>{
  const bot=fixture();
  let stopped=false;
  bot.pathfinder={goto:()=>new Promise(()=>{}),setGoal:goal=>{stopped=goal===null;}};
  await assert.rejects(verifiedGoto(bot,{isEnd:()=>false},()=>false,5),/timed out/);
  assert.equal(stopped,true);
});

test('an unreachable route reports failure rather than succeeding',async()=>{
  const bot=fixture();
  bot.pathfinder={setMovements(){},*getPathFromTo(){yield {result:{status:'noPath',path:[]}};}};
  await assert.rejects(navigatePlayer(bot,new Vec3(50,20,0),{},class {},()=>false),/No reachable/);
});
