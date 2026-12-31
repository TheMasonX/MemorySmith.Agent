import createItem from 'prismarine-item';
import { normalizeGameMode } from './gameModeState.js';

// A single item supplies repeated creative placements. Never replace another
// stack or grant items to the closest player when the inventory is full.
export async function supplyCreativeBlock(bot, name) {
  const creative = () => normalizeGameMode(bot.game?.gameMode) === 'creative';
  if (!creative() || !/^[a-z0-9_]+$/.test(name)) return null;
  const definition = bot.registry.itemsByName[name];
  if (!definition) return null;
  const find = () => bot.inventory.items().find(item => item.name === name);
  const existing = find();
  if (existing) return existing;
  const slot = bot.inventory.firstEmptyInventorySlot();
  if (slot == null || slot < 9 || slot > 44 || bot.inventory.slots[slot]) return null;

  const Item = createItem(bot.registry);
  try {
    await bot.creative.setInventorySlot(slot, new Item(definition.id, 1));
  } catch (error) {
    console.warn('[creative] slot update failed:', error.message);
  }
  if (!creative()) return null;
  if (!find()) {
    bot.chat('/give @s ' + name + ' 1');
    for (let tick = 0; tick < 20 && !find(); tick++) await bot.waitForTicks(1);
  }
  return creative() ? find() ?? null : null;
}
