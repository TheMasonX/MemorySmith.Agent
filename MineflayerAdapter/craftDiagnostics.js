/**
 * Explains why `bot.recipesFor` returned nothing, naming the missing ingredients
 * of whichever recipe is closest to being craftable.
 */
export function describeMissingRecipe(bot, itemId, itemName, count) {
  const recipes = bot.recipesAll(itemId, null, true);
  if (!recipes || recipes.length === 0) {
    return { message: `No recipe found for: ${itemName} (no crafting recipe exists)`, missing: [] };
  }

  const shortfalls = recipes.map(recipe => {
    const batches = Math.ceil(count / (recipe.result.count || 1));
    return recipe.delta
      .filter(d => d.count < 0)
      .map(d => ({
        item: bot.registry.items[d.id]?.name ?? `item ${d.id}`,
        count: -d.count * batches - bot.inventory.count(d.id, d.metadata),
      }))
      .filter(d => d.count > 0);
  });

  // With nothing held every wood variant ties, so prefer the most common one.
  const total = list => list.reduce((sum, d) => sum + d.count, 0);
  const isOak = list => list.some(d => d.item.startsWith('oak_'));
  const missing = shortfalls.sort((a, b) => total(a) - total(b) || isOak(b) - isOak(a))[0];

  const detail = missing.length === 0
    ? ''
    : ` (missing ${missing.map(d => `${d.count}x ${d.item}`).join(', ')} for ${count}x ${itemName})`;
  return { message: `No recipe found for: ${itemName}${detail}`, missing };
}
