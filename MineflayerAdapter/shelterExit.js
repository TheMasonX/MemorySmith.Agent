import { saveReceipt, clearReceipt } from './shelterReceipt.js';
import { Vec3 } from 'vec3';

const up = new Vec3(0,1,0);
const shelters = new WeakMap();

// Never infer ownership from the shape of someone else's build.
export function rememberExit(bot, feet, underground) {
  saveReceipt(bot,feet,underground);
  const snapshot = position => ({position,name:bot.blockAt(position)?.name});
  const exits = underground ? [] : [[1,0],[0,1],[-1,0],[0,-1]].map(([x,z])=>({
    surface:feet.offset(2*x,0,2*z),
    cells:[snapshot(feet.offset(x,1,z)),snapshot(feet.offset(x,0,z))]
  })).filter(exit=>exit.cells.every(c=>c.name && c.name !== 'air' && c.name !== 'crafting_table'));
  shelters.set(bot,{feet,underground,exits,roof:snapshot(feet.offset(0,2,0)),cells:underground ? [snapshot(feet.offset(0,2,0))] : []});
}

export function stationWall(bot) {
  const record = shelters.get(bot);
  if (!record || record.underground || !bot.entity.position.floored().equals(record.feet)) return null;
  // Leave at least one usable exit. Prefer the wall facing an obstruction.
  const blocked = record.exits.find(exit=>bot.blockAt(exit.surface)?.name !== 'air');
  const exit = blocked ?? record.exits.at(-1);
  if (!exit || record.exits.length < 2) return null;
  const cell = exit.cells[1];
  if (!cell.name.endsWith('_planks') && cell.name !== 'dirt') return null;
  if (bot.blockAt(cell.position)?.name !== cell.name) return null;
  const reference = bot.blockAt(cell.position.offset(0,-1,0));
  if (reference?.boundingBox !== 'block') return null;
  return {position:cell.position,reference};
}

export function forgetExit(bot) {
  clearReceipt(bot);
  shelters.delete(bot);
}

export async function fillStep(bot, feet, check) {
  const dirt = bot.inventory.items().find(i => i.name === 'dirt');
  if (!dirt) throw new Error('Need dirt to climb out');
  await bot.equip(dirt,'hand');
  check();
  const below = bot.blockAt(feet.minus(up));
  if (below?.boundingBox !== 'block' || bot.blockAt(feet)?.name !== 'air')
    throw new Error('Cannot refill refuge safely');
  bot.setControlState('jump',true);
  try {
    for (let tick=0; tick<10; tick++) {
      await bot.waitForTicks(1);
      check();
      if (bot.entity.position.y > feet.y + 1.04) {
        await bot.placeBlock(below,up);
        break;
      }
    }
  } finally {
    bot.setControlState('jump',false);
  }
  await bot.waitForTicks(10);
  if (!bot.entity.position.floored().equals(feet.plus(up)) || bot.blockAt(feet)?.name !== 'dirt')
    throw new Error('Could not confirm refuge step');
}

function chooseExit(bot,record) {
  const owned = record.exits.filter(e=>e.cells.every(c=>bot.blockAt(c.position)?.name===c.name));
  const clear = p=>[p,p.plus(up)].every(q=>bot.blockAt(q)?.name==='air');
  const straight = owned.find(e=>clear(e.surface));
  if (straight) return straight;

  // A one-block ledge can be a stair. Open the roof for jump clearance,
  // leave the lower wall in place, and never mine the obstacle outside.
  const roof = record.roof;
  if (roof?.name && roof.name!=='air' && bot.blockAt(roof.position)?.name===roof.name &&
      bot.blockAt(roof.position.plus(up))?.name==='air') {
    for (const e of owned) {
      const step = e.cells[0].position;
      if (!clear(step.plus(up))) continue;
      for (const height of [1,2]) {
        const landing = e.surface.offset(0,height,0);
        if (clear(landing) && bot.blockAt(landing.minus(up))?.boundingBox==='block')
          return {surface:landing,cells:[roof,e.cells[0]]};
      }
    }
  }
  // The space directly ahead may be blocked while a left or right turn is open.
  for (const e of owned) {
    const doorway = e.cells[1].position;
    const d = doorway.minus(record.feet);
    for (const sign of [-1,1]) {
      const turn = doorway.offset(sign*d.z,0,sign*d.x);
      if (clear(turn) && bot.blockAt(turn.minus(up))?.boundingBox==='block')
        return {surface:turn,cells:e.cells};
    }
  }
  return null;
}

// Leaving is tied to a new travel request. Dawn alone does not mean it is safe.
export async function leaveShelter(bot, stopped, hostiles, playerCommand = false) {
  let record = shelters.get(bot);
  // A repaired refuge or reconnect can leave no ownership record. For an
  // explicit player travel request, recognize a narrow natural soil shaft.
  if (!record && playerCommand && bot.game.gameMode === 'survival') {
    const feet = bot.entity.position.floored();
    const soil = new Set(['dirt','grass_block','stone','cobblestone','bedrock']);
    const sides = [up.offset(1,-1,0),up.offset(-1,-1,0),up.offset(0,-1,1),up.offset(0,-1,-1)];
    if (soil.has(bot.blockAt(feet.minus(up))?.name) &&
        soil.has(bot.blockAt(feet.offset(0,2,0))?.name) &&
        sides.every(d=>[0,1].every(y=>soil.has(bot.blockAt(feet.plus(d).offset(0,y,0))?.name)))) {
      record = {feet,underground:true,cells:[{position:feet.offset(0,2,0),name:bot.blockAt(feet.offset(0,2,0)).name}]};
      shelters.set(bot,record);
    }
  }
  if (!record) return;
  const { feet, underground } = record;
  if (!bot.entity.position.floored().equals(feet)) return forgetExit(bot);
  // A player travel request can use the navigator's bounded natural-block escape.
  // Leave the refuge intact when there is insufficient material for a pillar.
  if (playerCommand && underground) {
    const dirtCount = bot.inventory.items().filter(i=>i.name==='dirt').reduce((n,i)=>n+i.count,0);
    // A soil cap can supply the third block after it is dug and collected.
    const capName = bot.blockAt(feet.offset(0,2,0))?.name;
    const recoverable = capName === 'dirt' || capName === 'grass_block' ? 1 : 0;
    if (dirtCount + recoverable < 3) return forgetExit(bot);
  }
  const exit = underground ? null : chooseExit(bot,record);
  if (!underground && !exit) throw new Error('Shelter exit changed or obstructed');
  const surface = underground ? feet.offset(0,3,0) : exit.surface;
  const cells = underground ? record.cells : exit.cells;
  const check = () => {
    if (stopped() || bot.health <= 0 || bot.game.gameMode !== 'survival')
      throw new Error('Shelter exit interrupted');
  };
  check();
  if (!playerCommand && Object.values(bot.entities).some(e => e.type === 'mob' && hostiles.has(e.name) &&
      e.position.distanceTo(surface) < 9)) throw new Error('Hostile mob near shelter exit');
  if ([surface,surface.plus(up)].some(p => bot.blockAt(p)?.name !== 'air'))
    throw new Error('Shelter exit obstructed');
  if (underground && bot.inventory.items().filter(i=>i.name==='dirt').reduce((n,i)=>n+i.count,0)<(playerCommand ? 0 : 2))
    throw new Error('Need two spare dirt to climb out');
  for (const cell of cells) {
    check();
    const block = bot.blockAt(cell.position);
    if (block?.name === 'air') continue;
    if (block?.name !== cell.name &&
        !(playerCommand && underground && ['dirt','grass_block','stone','cobblestone'].includes(block?.name)))
      throw new Error('Shelter exit changed');
    await bot.dig(block);
  }
  if (underground) {
    await bot.waitForTicks(16);
    for (let y=0; y<3; y++) await fillStep(bot,feet.offset(0,y,0),check);
  }
  forgetExit(bot);
}
