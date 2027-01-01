import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { diagnoseMissingHarvest, explicitTargetRefusal, overheadHazard, scanHarvestCandidates, selectHarvestTarget } from '../harvestTargets.js';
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

// Block types for the scan fixtures: matching lists these numeric ids.
const TYPE_OF = { air: 0, stone: 1, oak_log: 2, oak_planks: 3, sand: 4 };

function scanBot(cells) {
  const key = p => `${p.x},${p.y},${p.z}`;
  const blockAt = p => {
    const name = cells.get(key(p)) ?? 'air';
    return { name, type: TYPE_OF[name], boundingBox: name === 'air' ? 'empty' : 'block' };
  };
  return {
    entity: { position: new Vec3(0, 3, 0) },
    blockAt,
    findBlocks: ({ matching }) => [...cells.keys()]
      .filter(k => matching.includes(TYPE_OF[cells.get(k)]))
      .map(k => { const [x, y, z] = k.split(',').map(Number); return new Vec3(x, y, z); }),
  };
}

test('scan lists nearest matching blocks with a harvest verdict, structure and hazard reasons', () => {
  const bot = scanBot(new Map([
    ['1,3,0', 'stone'],
    ['2,3,0', 'oak_log'], ['2,3,1', 'oak_planks'],
    ['3,3,0', 'stone'], ['3,4,0', 'sand'],
    ['4,3,0', 'stone'],
  ]));
  const blocks = scanHarvestCandidates(bot, [TYPE_OF.stone, TYPE_OF.oak_log], 10, 2);
  assert.deepEqual(blocks.map(b => [b.x, b.harvestable, b.reason]), [[1, true, null], [2, false, 'structure']]);
  const all = scanHarvestCandidates(bot, [TYPE_OF.stone], 10, 8);
  assert.equal(all.find(b => b.x === 3).reason, 'gravityAbove');
  assert.equal(all.find(b => b.x === 1).name, 'stone');
});

test('explicit mine target is refused for a wrong block, a structure, a hazard, or repeated dig failure', () => {
  const bot = scanBot(new Map([
    ['1,3,0', 'stone'], ['2,3,0', 'oak_log'], ['2,3,1', 'oak_planks'],
    ['3,3,0', 'stone'], ['3,4,0', 'sand'],
  ]));
  const ids = [TYPE_OF.stone];
  assert.equal(explicitTargetRefusal(bot, ids, new Vec3(1, 3, 0), new Map()), null);
  assert.match(explicitTargetRefusal(bot, ids, new Vec3(9, 3, 9), new Map()), /not a matching block/);
  assert.match(explicitTargetRefusal(bot, [TYPE_OF.oak_log], new Vec3(2, 3, 0), new Map()), /built structure/);
  assert.match(explicitTargetRefusal(bot, ids, new Vec3(3, 3, 0), new Map()), /hazard above/);
  assert.match(explicitTargetRefusal(bot, ids, new Vec3(1, 3, 0), new Map([['1,3,0', MAX_DIG_FAILURES]])), /failed to dig/);
});

test('dirt collection does not chase a drop into a deeper layer',()=>{
  const bot = {
    entity: { position:new Vec3(0,3,0) },
    findBlocks:()=>[new Vec3(1,2,0),new Vec3(3,3,0)],
    blockAt:p=>p.y===(p.x===1?2:3) ? {name:'dirt',type:1} : {name:'air',boundingBox:'empty'}
  };
  assert.equal(selectHarvestTarget(bot,[1],new Map(),3).y,3);
});

test('salvage opts in to structural timber while preserving hazard and footing checks',()=>{
  const bot=scanBot(new Map([['2,3,0','oak_log'],['2,3,1','oak_planks']]));
  const pos=new Vec3(2,3,0);
  const ids=[TYPE_OF.oak_log];
  assert.match(explicitTargetRefusal(bot,ids,pos,new Map()),/structure/);
  assert.equal(explicitTargetRefusal(bot,ids,pos,new Map(),true),null);
  bot.entity.position=pos.offset(0,1,0);
  assert.ok(explicitTargetRefusal(bot,ids,pos,new Map(),true));
});
