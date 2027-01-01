import test from 'node:test';
import assert from 'node:assert/strict';
import { describeMissingRecipe } from '../craftDiagnostics.js';

const names = { 1: { name: 'stick' }, 2: { name: 'coal' }, 3: { name: 'charcoal' } };
const torch = fuel => ({ result: { count: 4 }, delta: [{ id: fuel, count: -1 }, { id: 1, count: -1 }, { id: 9, count: 4 }] });
const botWith = (held, recipes) => ({
  registry: { items: names },
  inventory: { count: id => held[id] ?? 0 },
  recipesAll: () => recipes,
});

test('names the shortfall of the closest recipe, in whole batches', () => {
  const bot = botWith({ 3: 1 }, [torch(2), torch(3)]);
  const { message, missing } = describeMissingRecipe(bot, 9, 'torch', 5);
  assert.deepEqual(missing, [{ item: 'charcoal', count: 1 }, { item: 'stick', count: 2 }]);
  assert.equal(message, 'No recipe found for: torch (missing 1x charcoal, 2x stick for 5x torch)');
});

test('says when an item cannot be crafted at all', () => {
  const { message } = describeMissingRecipe(botWith({}, []), 9, 'diamond', 1);
  assert.equal(message, 'No recipe found for: diamond (no crafting recipe exists)');
});

test('counts only the required metadata variant, matching recipesFor', () => {
  const recipe = { result: { count: 1 }, delta: [{ id: 2, metadata: 1, count: -2 }] };
  const bot = botWith({}, [recipe]);
  bot.inventory.count = (id, metadata) => metadata == null ? 10 : 0;
  assert.deepEqual(describeMissingRecipe(bot, 9, 'example', 1).missing, [{ item: 'coal', count: 2 }]);
});

test('reports no shortage when the required variant is held', () => {
  const recipe = { result: { count: 1 }, delta: [{ id: 2, metadata: 1, count: -2 }] };
  const bot = botWith({}, [recipe]);
  bot.inventory.count = (id, metadata) => metadata === 1 ? 2 : 0;
  assert.deepEqual(describeMissingRecipe(bot, 9, 'example', 1).missing, []);
});
