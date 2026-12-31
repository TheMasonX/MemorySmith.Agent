const foods = new Set(['bread','cooked_beef','cooked_porkchop','cooked_chicken','cooked_mutton',
  'cooked_rabbit','cooked_cod','cooked_salmon','apple','baked_potato','carrot','melon_slice']);
const armorSlots = [
  {slot:'head', index:5, suffix:'helmet'}, {slot:'torso', index:6, suffix:'chestplate'},
  {slot:'legs', index:7, suffix:'leggings'}, {slot:'feet', index:8, suffix:'boots'}
];
const armorRank = {leather:1, golden:2, chainmail:3, iron:4, turtle:4, diamond:5, netherite:6};

export function edibleFood(items) {
  return items.find(item=>foods.has(item.name));
}

export async function consumeFood(bot, stopped) {
  if (bot.game.gameMode !== 'survival') throw new Error('Eating requires survival mode');
  if (bot.food >= 20) return false;
  const food = edibleFood(bot.inventory.items());
  if (!food) throw new Error('No safe food available');
  if (stopped()) throw new Error('Eating stopped');
  await bot.equip(food,'hand');
  if (stopped()) throw new Error('Eating stopped');
  await bot.consume();
  return true;
}

function rank(name) {
  return armorRank[name?.split('_')[0]] ?? 0;
}

export async function equipArmor(bot, stopped) {
  let equipped = 0;
  for (const {slot,index,suffix} of armorSlots) {
    if (stopped()) throw new Error('Armor equip stopped');
    const current = bot.inventory.slots[index];
    const best = bot.inventory.items().filter(item=>item.name.endsWith('_'+suffix) && rank(item.name)>rank(current?.name))
      .sort((a,b)=>rank(b.name)-rank(a.name))[0];
    if (!best) continue;
    await bot.equip(best,slot);
    if (bot.inventory.slots[index]?.name !== best.name) throw new Error(`Could not confirm ${slot} armor`);
    equipped++;
  }
  return equipped;
}
