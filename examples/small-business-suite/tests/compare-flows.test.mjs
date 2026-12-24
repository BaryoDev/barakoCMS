import test from 'node:test';
import assert from 'node:assert/strict';
import { compareFlows } from '../web/compare/flows.mjs';

const rows = await compareFlows();

test('Each piece of work gives the amount worked out by hand, before and now', () => {
  assert.deepEqual(rows.map((r) => [r.id, r.earlier, r.suite, r.difference]), [
    ['deposit-returned-twice', '800.00', '400.00', '-400.00'], // 1,000.00 - 600.00 = 400.00, and it was given twice.
    ['refund-then-balance', '0.00', '1000.00', '1000.00'],
    ['equal-payments', '75.00', '150.00', '75.00'],
    ['paid-after-midnight', '0.00', '1500.00', '1500.00'],
    ['cheques-at-closing', '2.00', '5000.00', '4998.00'],
    ['books-of-the-day', '2000.00', '0.00', '-2000.00'], // 5,080.00 + 320.00 - 3,400.00.
    ['stay-over-month-end', '0.00', '1500.00', '1500.00'],
  ]);
});

test('The rows have the shape of the price rows, and every difference has its reason', () => {
  assert.equal(rows.length, 7);
  for (const row of rows) {
    assert.deepEqual(Object.keys(row).sort(), ['difference', 'earlier', 'given', 'id', 'reason', 'same', 'sameRule', 'suite']);
    assert.equal(row.same, row.sameRule, row.id);
    assert.ok(row.reason.length > 20 && row.given.length > 20, row.id);
  }
});
