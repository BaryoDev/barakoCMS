// A few days of a made-up shop, run by the commands alone and compared with a record of its own. The long runs are started by hand: tools/simulate-shop.mjs.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { simulate } from '../tools/simulate-shop.mjs';
import { Checks } from '../tools/simulate-shop/checks.mjs';
import { workMeanwhile } from '../tools/simulate-shop/meanwhile.mjs';

const words = (findings) => findings.map(({ kind, date, detail }) => `${date} ${kind}: ${detail}`).join('\n');

test('A shop over the end of a month agrees with a record kept beside it, and one centavo changed anywhere is seen', async () => {
  const { shop, findings, proof } = await simulate({ start: '2025-01-26', days: 12, salesPerDay: 9, seed: 17, listCap: 90, prove: true });
  const { counts } = shop.record;
  assert.ok(counts.sell > 100 && counts.returnGoods > 3 && counts.receiveDelivery > 5 && counts.closeMonth > 0, JSON.stringify(counts));
  assert.ok(counts['lists too long to be read at once'] > 20, 'the limit of the store was never reached');
  assert.ok(shop.compared > 1000, `only ${shop.compared} comparisons`);
  assert.equal(words(findings), '');
  assert.ok(proof.length > 500, `only ${proof.length} kinds of figures were changed`);
  assert.deepEqual(proof.filter((row) => !row.isSeen).map((row) => row.what), []);
});

test('A shop that is not registered for VAT and never sells what it does not have agrees too', async () => {
  const { shop, findings } = await simulate({ start: '2025-06-24', days: 8, salesPerDay: 11, seed: 8, vat: 'later', changeAfter: 5, belowZero: 'Refuse' });
  assert.ok(shop.record.counts.sell > 60 && shop.record.counts.refused > 5, JSON.stringify(shop.record.counts));
  assert.equal(words(findings), '');
});

test('Whatever is sold, voided, delivered or posted while balances are kept and reports are read, the month before stays right', async () => {
  const { shop, findings } = await simulate({ start: '2025-01-25', days: 8, salesPerDay: 4, seed: 9 });
  const { rounds, kept, wrong } = await workMeanwhile(shop, new Checks(shop), { more: 5 });
  assert.ok(rounds > 60 && kept > rounds / 2, `only ${rounds} rounds, ${kept} balances kept`);
  assert.equal(words(findings), '');
  assert.deepEqual(wrong, []);
});
