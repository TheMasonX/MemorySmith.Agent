import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from "vec3";
import { nearestThreat, retreat } from '../defense.js';

test('defense excludes players, neutral mobs, distant threats and creative mode', () => {
  const mob = (name, distance, type = 'mob') => ({ name, type, position: { distanceTo: () => distance } });
  const slime = mob('slime', 2);
  const entities = [mob('zombie', 1, 'player'), mob('enderman', 1), mob('wolf', 1), mob('zombie', 5), slime];
  const bot = { health: 20, game: { gameMode: 0 }, entity: {}, nearestEntity: f => entities.find(f) };
  assert.equal(nearestThreat(bot), slime);
  bot.game.gameMode = 1;
  assert.equal(nearestThreat(bot), null);
});

test('a blocked retreat tries another safe destination', async()=>{
  let attempts = 0;
  const bot = {
    entity:{position:new Vec3(0,4,0)},
    entities:[{type:'mob',name:'slime',position:new Vec3(2,4,0)}],
    blockAt:p=>({name:p.y===3?'grass_block':'air'}),
    pathfinder:{async goto(){
      if (++attempts === 1) throw Object.assign(new Error(),{name:'NoPath'});
    }}
  };
  assert.equal(await retreat(bot,class {},()=>false),true);
  assert.equal(attempts,2);
});
