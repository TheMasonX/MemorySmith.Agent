import test from 'node:test';
import assert from 'node:assert/strict';
import { Vec3 } from 'vec3';
import { sealedRoom, nearbyRooms, enterNearbyRoom } from '../rooms.js';

function house() {
  const door = new Vec3(0,1,2);
  const bot = {
    players:{}, entities:{}, entity:{position:new Vec3(0.5,1,5.5)},
    registry:{blocksByName:{oak_door:{name:'oak_door',id:1}}},
    open:false, findBlocks:()=>[door],
    async activateBlock(){bot.open=!bot.open;},
    async waitForTicks(){},
    blockAt(p) {
      if (p.equals(bot.hole ?? new Vec3(0,0,50))) return {name:'air'};
      if (p.x===0 && p.z===2 && [1,2].includes(p.y)) return {
        name:'oak_door',getProperties:()=>({open:bot.open,half:p.y===1?'lower':'upper'})
      };
      if (p.y===0 || (Math.max(Math.abs(p.x),Math.abs(p.z))<=2 &&
        (p.y===4 || Math.abs(p.x)===2 || Math.abs(p.z)===2))) {
        return {name:'stone',boundingBox:'block',shapes:[[0,0,0,1,1,1]]};
      }
      return {name:'air'};
    },
    pathfinder:{async goto(p){bot.entity.position=p.offset(0.5,0,0.5);}}
  };
  bot.players.Leo={entity:bot.entity};
  return bot;
}

test('recognize rooms but reject breaches, open doors, and threats inside',()=>{
  const bot=house();
  const feet=new Vec3(0,1,0);
  assert.equal(sealedRoom(bot,feet),true);
  bot.open=true;
  assert.equal(sealedRoom(bot,feet),false);
  bot.open=false;
  for (const hole of [new Vec3(1,4,1),new Vec3(-2,3,1),new Vec3(1,0,0)]) {
    bot.hole=hole;
    assert.equal(sealedRoom(bot,feet),false);
  }
  bot.hole=null;
  bot.entities.mob={type:'mob',name:'zombie',position:feet};
  assert.equal(sealedRoom(bot,feet),false);
  assert.equal(nearbyRooms(bot).length,0);
});

test('use an existing room and close the entrance after crossing',async()=>{
  const bot=house();
  assert.equal(nearbyRooms(bot).length,1);
  assert.equal(await enterNearbyRoom(bot,Vec3,()=>false),true);
  assert.equal(bot.open,false);
  assert.equal(bot.entity.position.z,1.5);
});

test('interrupted entrance restores the original closed door',async()=>{
  const bot=house();
  assert.equal(await enterNearbyRoom(bot,Vec3,()=>bot.open),false);
  assert.equal(bot.open,false);
});
