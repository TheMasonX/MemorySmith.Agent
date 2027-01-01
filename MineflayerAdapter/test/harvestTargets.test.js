import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { diagnoseMissingHarvest, overheadHazard, selectHarvestTarget } from '../harvestTargets.js';
import { MAX_DIG_FAILURES } from '../config.js';

test('hazard uses the actual block position, including after walking to it', () => {
  const target = new Vec3(11, 4, 30);
  for (const [name, expected] of [['sand','gravityAbove'], ['blue_concrete_powder','gravityAbove'],
    ['water','liquidAbove'], ['lava','liquidAbove'], ['air', null]]) {
    const bot = { blockAt(pos) {
      assert.deepEqual(pos, new Vec3(11, 5, 30));
      return { name };
    }};
    assert.equal(overheadHazard(bot, target), expected);
  }
  assert.equal(overheadHazard({blockAt: () => null}, target), 'unknownAbove');
});

test('search skips hazardous and unreachable blocks and widens beyond protected candidates', () => {
  const point = x => new Vec3(x, 3, 0);
  const bot = {
    entity: { position: new Vec3(0,4,0) },
    findBlocks: ({count}) => Array.from({length:count}, (_,i) => point(i+1)),
    blockAt: p => p.y === 3 ? {name:'stone',type:1} : {name:p.x < 24 ? 'gravel' : 'air'}
  };
  const failures = new Map([['24,3,0', MAX_DIG_FAILURES]]);
  assert.equal(selectHarvestTarget(bot, [1], failures).x, 25);
  assert.equal(selectHarvestTarget(bot, [1], new Map()).x, 24);
  assert.equal(selectHarvestTarget(bot, [2], failures), null);
});

test('diagnosis counts wanted logs refused by the structure guard and lists harvestable substitutes',()=>{
  // Spruce logs at x=2 and x=3 have planks beside them (a built structure); birch at x=4 is a clean tree.
  const grid = new Map([
    ['1,3,0','oak_log'], ['2,3,0','spruce_log'], ['3,3,0','spruce_log'], ['4,3,0','birch_log'],
    ['2,3,1','oak_planks'], ['2,4,0','oak_leaves'], ['4,4,0','oak_leaves'],
  ]);
  const key = p => `${p.x},${p.y},${p.z}`;
  const blockAt = p => grid.has(key(p)) ? { name: grid.get(key(p)), boundingBox: 'block' } : { name: 'air', boundingBox: 'empty' };
  const bot = {
    entity: { position: new Vec3(0, 3, 0) },
    blockAt,
    findBlocks: ({ matching }) => {
      const ids = Array.isArray(matching) ? matching : [matching];
      return [...grid.entries()].filter(([, name]) => ids.includes(name))
        .map(([k]) => { const [x, y, z] = k.split(',').map(Number); return new Vec3(x, y, z); });
    },
  };
  const result = diagnoseMissingHarvest(bot, 'oak_log', ['spruce_log', 'birch_log'], 10);
  assert.equal(result.structureBlocked, 1);
  assert.deepEqual(result.alternatives, { birch_log: 1 });
});

test('dirt collection does not chase a drop into a deeper layer',()=>{
  const bot = {
    entity: { position:new Vec3(0,3,0) },
    findBlocks:()=>[new Vec3(1,2,0),new Vec3(3,3,0)],
    blockAt:p=>p.y===(p.x===1?2:3) ? {name:'dirt',type:1} : {name:'air',boundingBox:'empty'}
  };
  assert.equal(selectHarvestTarget(bot,[1],new Map(),3).y,3);
});
