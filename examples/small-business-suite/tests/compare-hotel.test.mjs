import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { compile } from '../web/engine/expression.mjs';
import { comparePrices, priceCases } from '../web/compare/hotel.mjs';

const shared = JSON.parse(readFileSync(new URL('../package/parts/shared.json', import.meta.url), 'utf8'));
const computed = shared.fieldGroups.priceLine.filter((f) => f.computed).map((f) => [f.name, compile(f.computed.expression)]);
export const price = (data) => computed.reduce((row, [name, formula]) => ({ ...row, [name]: formula.evaluate(row, { now: new Date(0), timeZone: 'Asia/Manila' }) }), { ...data });

test('Every old and new result that differs has a stated reason, and every "same" is the same to the centavo', () => {
  const rows = comparePrices(price);
  assert.equal(rows.length, 14);
  for (const row of rows) assert.equal(row.same, row.sameRule, `${row.id}: ${row.earlier} and ${row.suite}`);
  assert.equal(new Set(priceCases.map((c) => c.id)).size, 14);
});

test('One senior alone in a 1,120.00 room pays 800.00, where the earlier methods gave 800.00, 920.00 and 896.00', () => {
  const by = Object.fromEntries(comparePrices(price).map((r) => [r.id, [r.earlier, r.suite]]));
  assert.deepEqual(by['senior-alone-room'], ['800.00', '800.00']);
  assert.deepEqual(by['senior-alone-bill'], ['920.00', '800.00']);
  assert.deepEqual(by['senior-alone-till'], ['896.00', '800.00']);
});
