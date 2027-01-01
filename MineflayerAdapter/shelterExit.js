import { Vec3 } from 'vec3';

const up = new Vec3(0,1,0);
const shelters = new WeakMap();

// Never infer ownership from the shape of someone else's build.
export function rememberExit(bot, feet, underground) {
  const cells = underground ? [feet.offset(0,2,0)] : [feet.offset(1,1,0), feet.offset(1,0,0)];
  shelters.set(bot, { feet, underground, cells:cells.map(position=>({
    position, name:bot.blockAt(position).name
  })) });
}

export function forgetExit(bot) {
  shelters.delete(bot);
}

async function fillStep(bot, feet, check) {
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
  const { feet, underground, cells } = record;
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
  const surface = underground ? feet.offset(0,3,0) : feet.offset(2,0,0);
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
