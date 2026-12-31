import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { skyPhase, nightObservations, buildShelter, shelterCells } from '../nightWatch.js';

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
