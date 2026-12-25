import test from 'node:test';
import assert from 'node:assert/strict';
import { REASONS, explain } from '../web/compare/explain.mjs';
import { answerTo } from '../web/compare/explain/refused.mjs';
import { FACTS, sampleOf } from '../web/compare/explain/facts.mjs';
import { HOTEL } from '../web/compare/explain/hotel.mjs';
import { SHOP } from '../web/compare/explain/shop.mjs';
import { Shop } from '../web/compare/explain/shop-desk.mjs';
import { createOrder, receiveDelivery } from '../web/parts/inventory/commands.mjs';
import { CommandError } from '../web/engine/errors.mjs';

const PAPERS = ['biz_purchase_order', 'biz_receiving_report', 'biz_sales_order'];
const paper = (...costs) => ({ lines: costs.map((cost, i) => ({ item: `Item ${i}`, cost, quantity: '2.00' })) });
const plain = (value) => JSON.stringify(Array.isArray(value) ? value.map((row) => JSON.stringify(row)).sort() : value);

/** Every field where the two differ, or where the suite has nothing, without a reason that says why. */
function unexplained({ earlier, suite, reasons }) {
  const fields = [...new Set([...Object.keys(earlier), ...Object.keys(suite)])];
  assert.ok(fields.length > 0);
  return fields.filter((field) => (suite[field] === null || plain(earlier[field]) !== plain(suite[field])) && (!REASONS[reasons[field]] || reasons[field] === 'causeNotFound'));
}

for (const calc of PAPERS) {
  test(`${calc}: a cost below zero is not accepted, and the earlier paper keeps its figures`, async () => {
    const { earlier, suite, reasons } = await explain(calc, paper('10.00', '-5.00'));
    assert.deepEqual(earlier, { accepted: 'yes', screen_total: '10.00', saved_quantities: ['2.00', '2.00'], printed_line_totals: ['20.00', '-10.00'], printed_total: '10.00' });
    assert.deepEqual(suite, { accepted: 'no', screen_total: null, saved_quantities: null, printed_line_totals: null, printed_total: null });
    assert.deepEqual(reasons, Object.fromEntries(Object.keys(suite).map((field) => [field, 'factBelowZero'])));
  });
}

test('The commands of the suite refuse a cost or price below zero in plain words, and so does the store when they are passed by', async () => {
  const shop = await Shop.open();
  await shop.openShift();
  const item = await shop.addItem({ name: 'Goods', cost: 5, price: 5 });
  const line = { item, qty: 1, unitCost: -5 };
  await assert.rejects(shop.order([line]), { name: 'CommandError', message: 'A cost cannot be below zero.' });
  await assert.rejects(shop.receive([line]), { name: 'CommandError', message: 'A cost cannot be below zero.' });
  await assert.rejects(shop.sell([{ item, qty: 1, price: -5 }]), { name: 'CommandError', message: 'A price cannot be below zero.' });

  const ctx = { now: shop.now, businessDate: shop.day, user: shop.store.user, shift: shop.shift, settings: {}, id: () => crypto.randomUUID() };
  const input = { supplier: shop.supplier, location: shop.place, lines: [{ ...line, unitCost: 5 }] };
  for (const [type, command] of [['purchaseLine', createOrder], ['receiptLine', receiveDelivery]]) {
    const { steps } = await command(shop.store, input, ctx);
    const spoiled = steps.map((step) => (step.contentType === type ? { ...step, data: { ...step.data, UnitCost: -5 } } : step));
    assert.equal(spoiled.filter((step) => step.data?.UnitCost === -5).length, 1);
    await assert.rejects(shop.store.batch(spoiled), { name: 'StoreError', status: 400 });
  }
});

// Whatever is wrong with a fact, there is an answer.

function* factsIn(value, path = []) {
  if (value && typeof value === 'object' && Object.keys(value).length > 0) for (const [key, each] of Object.entries(value)) yield* factsIn(each, [...path, key]);
  else yield path;
}

function put(facts, path, value) {
  const copy = structuredClone(facts);
  const at = path.slice(0, -1).reduce((inside, key) => inside[key], copy);
  if (value === undefined && !Array.isArray(at)) delete at[path.at(-1)];
  else at[path.at(-1)] = value;
  return copy;
}

const WRONG = ['-5.00', '', 'abc', '99999999999999.00', null, undefined, -1, `1${'0'.repeat(40)}`, '1.23456789'];

test('Every calculation has its facts described, and answers a sample of them', async () => {
  const names = [...Object.keys(HOTEL), ...Object.keys(SHOP)];
  assert.equal(names.length, 43);
  assert.deepEqual(Object.keys(FACTS).sort(), names.sort());
  for (const calc of names) assert.deepEqual(unexplained(await explain(calc, sampleOf(FACTS[calc]))), [], calc);
});

test('A fact that is below zero, empty, missing, no number or far too large gets an answer with a reason, in every calculation', async () => {
  let tried = 0;
  for (const [calc, shape] of Object.entries(FACTS)) {
    const facts = sampleOf(shape);
    for (const path of factsIn(facts)) {
      const value = WRONG[tried % WRONG.length];
      tried += 1;
      const input = put(facts, path, value);
      const before = structuredClone(input);
      const answer = await explain(calc, input).catch((error) => assert.fail(`${calc} ${path.join('.')} = ${value}: ${error.stack}`));
      assert.deepEqual(unexplained(answer), [], `${calc} ${path.join('.')} = ${value}`);
      assert.deepEqual(input, before);
    }
  }
  assert.ok(tried > 350, String(tried));
});

// A refusal is not a pass by itself.

const refuse = (message) => { throw new CommandError(message); };
const shape = FACTS.pos_markup_price;
const taking = (work) => answerTo({ work, earlier: () => ({ selling_price_on_screen: '10.00' }), shape }, { cost: '-5.00', markup_percent: '8.00' });

test('A refusal that has nothing to do with the wrong fact gets no reason, so it does not count as explained', async () => {
  const { suite, reasons, refused } = await taking(async () => refuse('Open a shift first.'));
  assert.deepEqual(suite, { selling_price_on_screen: null });
  assert.deepEqual(reasons, {});
  assert.equal(refused, 'Open a shift first.');
});

test('A refusal that goes away when the fact is set right has that fact as its reason', async () => {
  const { suite, reasons } = await taking(async ({ cost }) => (Number(cost) < 0 ? refuse('A cost cannot be below zero.') : { earlier: {}, suite: {}, reasons: {} }));
  assert.deepEqual(suite, { selling_price_on_screen: null });
  assert.deepEqual(reasons, { selling_price_on_screen: 'factBelowZero' });
});

test('A fault in the comparison itself is not taken for a refusal', async () => {
  await assert.rejects(taking(async () => { throw new TypeError('A fault'); }), { name: 'TypeError', message: 'A fault' });
});

test('With two wrong facts the reason is the one that is refused by itself', async () => {
  const work = async ({ markup_percent: percent }) => (percent === 'abc' ? refuse('The mark-up is not a number.') : { earlier: {}, suite: {}, reasons: {} });
  const { reasons } = await answerTo({ work, earlier: () => ({ selling_price_on_screen: '10.00' }), shape }, { cost: '-5.00', markup_percent: 'abc' });
  assert.deepEqual(reasons, { selling_price_on_screen: 'factNotANumber' });
});
