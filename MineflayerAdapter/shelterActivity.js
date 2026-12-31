import { Vec3 } from 'vec3';
import { nightObservations } from './nightWatch.js';

const directions = [new Vec3(1,0,0),new Vec3(-1,0,0),new Vec3(0,0,1),new Vec3(0,0,-1)];
const foodNames = new Set(['bread','cooked_beef','cooked_porkchop','cooked_chicken',
  'cooked_mutton','cooked_rabbit','cooked_cod','cooked_salmon','apple','baked_potato','carrot','melon_slice']);

export async function shelterActivity(bot, choice, stopped) {
  const check = () => {
    if (stopped() || bot.health <= 0 || !nightObservations(bot).inShelter)
      throw new Error('Shelter activity interrupted');
  };
  check();
  if (choice === 'inspect' || choice === 'wait') return;
  if (choice === 'eat') {
    if (bot.food >= 20) return;
    const food = bot.inventory.items().find(i=>foodNames.has(i.name));
    if (!food) throw new Error('No safe food available');
    await bot.equip(food,'hand');
    check();
    await bot.consume();
    return;
  }
  if (bot.health < 14 || bot.food < 10) throw new Error('Too weak for shelter work');
  if (choice === 'craft_torches') {
    const id = bot.registry.itemsByName.torch?.id;
    const recipe = id == null ? null : bot.recipesFor(id,null,1,null).find(r=>!r.requiresTable);
    if (!recipe) throw new Error('No torch recipe available');
    await bot.craft(recipe,1,null);
    return;
  }
  if (choice === 'place_torch') {
    const torch = bot.inventory.items().find(i=>i.name==='torch');
    if (!torch) throw new Error('No torch available');
    const feet = bot.entity.position.floored();
    for (const side of directions) {
      const wall = bot.blockAt(feet.plus(side));
      if (wall?.boundingBox !== 'block' || bot.blockAt(feet)?.name !== 'air') continue;
      await bot.equip(torch,'hand');
      check();
      await bot.placeBlock(wall,side.scaled(-1));
      return;
    }
    throw new Error('No safe torch placement');
  }
  throw new Error('Unknown shelter activity');
}
