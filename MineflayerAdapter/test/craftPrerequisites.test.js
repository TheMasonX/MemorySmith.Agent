import test from 'node:test';
import assert from 'node:assert/strict';
import { craftMissingPrerequisites, waitForInventoryGain } from '../craftPrerequisites.js';

const LOG = 6;
const PLANKS = 5;
const STICK = 1;
const PICKAXE = 7;
const recipes = {
  [STICK]: [{ result: { id: STICK, count: 4 }, requiresTable: false, delta: [{ id: PLANKS, count: -2, metadata: null }, { id: STICK, count: 4, metadata: null }] }],
  [PLANKS]: [{ result: { id: PLANKS, count: 4 }, requiresTable: false, delta: [{ id: LOG, count: -1, metadata: null }, { id: PLANKS, count: 4, metadata: null }] }],
  [PICKAXE]: [{ result: { id: PICKAXE, count: 1 }, requiresTable: true, delta: [{ id: STICK, count: -2, metadata: null }, { id: PLANKS, count: -3, metadata: null }, { id: PICKAXE, count: 1, metadata: null }] }],
};

function makeBot(held) {
  const satisfies = (recipe, count, table) => {
    if (recipe.requiresTable && !table) return false;
    const batches = Math.ceil(count / recipe.result.count);
    return recipe.delta.every(d => d.count >= 0 || (held[d.id] ?? 0) + d.count * batches >= 0);
  };
  return {
    held,
    inventory: { count: id => held[id] ?? 0 },
    recipesAll: (id, _metadata, table) => (recipes[id] ?? []).filter(r => !r.requiresTable || table),
    recipesFor: (id, _metadata, count, table) => (recipes[id] ?? []).filter(r => satisfies(r, count, table)),
    craft: async (recipe, batches) => {
      for (const d of recipe.delta) held[d.id] = (held[d.id] ?? 0) + d.count * batches;
    },
  };
}

test('crafts planks from logs and sticks from planks for a table recipe', async () => {
  const bot = makeBot({ [LOG]: 2 });
  const steps = await craftMissingPrerequisites(bot, PICKAXE, 1, 3);

  assert.ok(steps, 'expected the prerequisite chain to complete');
  assert.ok(steps.some(step => step.itemId === STICK), 'expected sticks to be crafted');
  assert.ok(bot.recipesFor(PICKAXE, null, 1, true).length > 0, 'expected the pickaxe recipe to be satisfiable');
});

test('crafts the missing intermediate when some of it is already held', async () => {
  const bot = makeBot({ [LOG]: 2, [STICK]: 1 });
  const steps = await craftMissingPrerequisites(bot, PICKAXE, 1, 3);

  assert.ok(steps, 'expected the missing stick to be crafted');
  assert.ok(steps.some(step => step.itemId === STICK), 'expected a stick craft for the shortfall');
  assert.ok(bot.recipesFor(PICKAXE, null, 1, true).length > 0);
});

test('crafts nothing and returns null when no material chain exists', async () => {
  const bot = makeBot({});
  const steps = await craftMissingPrerequisites(bot, PICKAXE, 1, 3);

  assert.equal(steps, null);
  assert.deepEqual(bot.held, {});
});

test('waitForInventoryGain returns once a delayed craft result lands', async () => {
  const bot = { held: { [STICK]: 0 }, inventory: { count: (id) => bot.held[id] ?? 0 } };
  setTimeout(() => { bot.held[STICK] = 2; }, 150);

  const started = Date.now();
  const gain = await waitForInventoryGain(bot, STICK, 0, 2);

  assert.equal(gain, 2);
  assert.ok(Date.now() - started < 1500, 'should stop polling as soon as the gain is seen');
});

test('waitForInventoryGain reports the real shortfall when nothing lands', async () => {
  const bot = { inventory: { count: () => 0 } };
  const gain = await waitForInventoryGain(bot, STICK, 0, 1);

  assert.equal(gain, 0);
});
