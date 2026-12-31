import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { refugePlan, repairRefuge, safeDescent, skyPhase, nightObservations, buildShelter, shelterCells } from '../nightWatch.js';

function fixture() {
  const feet = new Vec3(0,4,0);
  const placed = new Set();
  const item = { name:'dirt', count:10 };
  const bot = {
    game:{ gameMode:'survival', dimension:'overworld' }, time:{ timeOfDay:14000 },
    entity:{ position:feet.offset(0.5,0,0.5), onGround:true },
    players:{}, health:20, inventory:{ items:()=>[item] }, heldItem:item,
    blockAt(position) {
      return position.y === 3 || placed.has(position.toString())
        ? { position, name:'dirt', boundingBox:'block', shapes:[[0,0,0,1,1,1]] }
        : { position, name:'air', boundingBox:'empty' };
    },
    async equip(stack) { this.heldItem = stack; },
    async placeBlock(ref,face) {
      placed.add(ref.position.plus(face).toString());
      item.count--;
    }
  };
  return { bot, placed, item, feet };
}

test('report only rough phases and avoid overworld guesses elsewhere',()=>{
  assert.deepEqual([0,4000,12000,14000,23500,undefined].map(skyPhase),
    ['morning','day','dusk','night','dawn','unknown']);
  const { bot } = fixture();
  bot.game.dimension = 'the_nether';
  assert.equal(nightObservations(bot).timeOfDay,'unknown');
});

test('ten placements seal a refuge, and a missing wall invalidates it',async()=>{
  const { bot, placed, item, feet } = fixture();
  await buildShelter(bot,()=>false);
  assert.equal(item.count,0);
  assert.deepEqual(nightObservations(bot),{ timeOfDay:'night', inShelter:true });
  placed.delete(shelterCells(feet)[0].toString());
  assert.equal(nightObservations(bot).inShelter,false);
});

test('stop and insufficient inventory prevent further placement',async()=>{
  const { bot, placed, item } = fixture();
  item.count = 9;
  await assert.rejects(buildShelter(bot,()=>false),/ten/);
  assert.equal(placed.size,0);
  item.count = 10;
  await assert.rejects(buildShelter(bot,()=>placed.size >= 2),/interrupted/);
  assert.equal(placed.size,2);
});

test('a descent needs known soil on every side and a safe final landing',()=>{
  const { bot, feet } = fixture();
  let missing;
  bot.blockAt = p => p.equals(missing ?? feet) ? null :
    { name:p.y >= 4 ? 'air' : p.y === 3 ? 'grass_block' : p.y === 0 ? 'bedrock' : 'dirt' };
  assert.equal(safeDescent(bot,feet),true);
  missing = feet.offset(0,-4,0);
  assert.equal(safeDescent(bot,feet),false);
  missing = feet.offset(1,-2,0);
  assert.equal(safeDescent(bot,feet),false);
  missing = null;
  bot.players.Alex = { entity:{ position:feet.offset(1,0,0) } };
  assert.equal(safeDescent(bot,feet),false);
});

test('repair an interrupted soil refuge from inside before gathering more', async()=>{
  const { bot, feet, item, placed } = fixture();
  const pocket = bot.blockAt;
  bot.blockAt = p => {
    if (p.y === 3 || placed.has(p.toString())) return pocket(p);
    if ((p.x || p.z) && p.z !== -1 && p.y <= 6) {
      return { ...pocket(feet.offset(0,-1,0)),position:p };
    }
    return pocket(p);
  };
  item.count = 2;
  assert.equal(refugePlan(bot),null);
  item.count = 6;
  assert.equal(refugePlan(bot).walls.length,2);
  await repairRefuge(bot,()=>false);
  assert.equal(item.count,3);
  assert.equal(nightObservations(bot).inShelter,true);
  assert.equal(refugePlan(bot),null);
});

test('shelter work refuses unsafe or unrecognized actions', async()=>{
  const { shelterActivity } = await import('../shelterActivity.js');
  const bot = { health:4, food:17, game:{dimension:'overworld'},
    entity:{position:new Vec3(0.5,4,0.5)}, time:{timeOfDay:14000},
    blockAt:()=>({name:'air',boundingBox:'empty'}) };
  await assert.rejects(shelterActivity(bot,'place_torch',()=>false),/interrupted/);
});

test('a rejected refuge roof is deferred instead of retried forever', async()=>{
  const { bot, feet } = fixture();
  let attempts = 0;
  bot.blockAt = p => {
    const solid = p.y === 3 || ((p.x !== 0 || p.z !== 0) && p.y <= 6);
    return {position:p,name:solid?'dirt':'air',boundingBox:solid?'block':'empty'};
  };
  bot.placeBlock = async()=>{ attempts++; throw new Error('Placement rejected'); };
  assert.ok(refugePlan(bot));
  await assert.rejects(repairRefuge(bot,()=>false),/Roof placement was rejected/);
  assert.equal(attempts,4);
  assert.equal(refugePlan(bot),null);
  assert.equal(safeDescent(bot,feet.offset(0,3,0)),false);
});
