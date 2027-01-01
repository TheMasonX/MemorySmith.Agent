/**
 * Crafts the intermediate ingredients needed for `itemId` from materials already held,
 * e.g. sticks from planks, or planks from logs. Returns the crafted steps, or null when
 * no recipe path can be completed. Only ingredients that do not need a crafting table
 * are made here; the caller handles the table for the top-level recipe.
 */
export async function craftMissingPrerequisites(bot, itemId, count, maxDepth) {
  const recipes = bot.recipesAll(itemId, null, true);
  for (const recipe of recipes) {
    const shortfalls = shortfallsFor(bot, recipe, count);
    if (shortfalls.length === 0) continue;

    const steps = [];
    let satisfied = true;
    for (const shortfall of shortfalls) {
      const ensured = await ensureItem(bot, shortfall.id, shortfall.count, 1, maxDepth, steps);
      if (!ensured) {
        satisfied = false;
        break;
      }
    }
    if (satisfied) return steps;
  }
  return null;
}

async function ensureItem(bot, itemId, count, depth, maxDepth, steps) {
  if (bot.inventory.count(itemId, null) >= count) return true;
  if (depth > maxDepth) return false;

  for (const recipe of bot.recipesAll(itemId, null, false)) {
    const shortfalls = shortfallsFor(bot, recipe, count);
    let satisfied = true;
    for (const shortfall of shortfalls) {
      if (!await ensureItem(bot, shortfall.id, shortfall.count, depth + 1, maxDepth, steps)) {
        satisfied = false;
        break;
      }
    }
    if (!satisfied) continue;

    const batches = Math.ceil(count / (recipe.result.count || 1));
    const craftable = bot.recipesFor(itemId, null, count, false).length > 0;
    if (!craftable) continue;
    await bot.craft(recipe, batches, null);
    steps.push({ itemId, batches });
    return true;
  }
  return false;
}

function shortfallsFor(bot, recipe, count) {
  const batches = Math.ceil(count / (recipe.result.count || 1));
  return recipe.delta
    .filter(d => d.count < 0)
    .map(d => ({ id: d.id, count: -d.count * batches - bot.inventory.count(d.id, d.metadata) }))
    .filter(d => d.count > 0);
}
