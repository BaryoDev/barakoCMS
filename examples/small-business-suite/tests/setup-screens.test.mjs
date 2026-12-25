// What Setup refuses about the ways to pay, and the words of the list for sorting on a phone.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { findMethod, mustStay } from '../web/parts/shared/pay-methods.mjs';
import { orderWords } from '../web/shell/table.mjs';
import { openShop } from './pos-helper.mjs';

test('A way to pay stays while an open shift has money in it, and the only one for cash always stays', async () => {
  const shop = await openShop({ goods: { soap: { price: 100, cost: 60, opening: 50 } } });
  shop.as('cashier');
  const list = async () => (await shop.rows('payMethod')).sort((a, b) => a.Sort - b.Sort);
  const off = async (kind, change = { Inactive: true }) => {
    const all = await list();
    const before = all.find((m) => m.Kind === kind && !m.Inactive);
    assert.ok(before, `the shop has ${kind}`);
    return mustStay(shop.store, { before, after: { ...before, ...change }, others: all.filter((m) => m.id !== before.id) });
  };
  assert.equal(await off('EWallet'), null, 'nothing was paid with it yet');
  await shop.sell([shop.line('soap', 1)], { payments: [shop.pay('EWallet', 100, { reference: 'R-1' })] });
  assert.match(await off('EWallet'), /was used in SH-\S+, which is still open\. Close that shift first/);
  assert.match(await off('EWallet', { Kind: 'Card' }), /still open/);
  assert.equal(await off('EWallet', { Name: 'Wallet' }), null, 'a new name is always possible');
  assert.match(await off('Cash'), /only way to pay in cash/);
  assert.match(await off('Cash', { Kind: 'Card' }), /only way to pay in cash/);

  shop.as('owner');
  await shop.add('payMethod', { Name: 'Petty cash', Kind: 'Cash', Inactive: true });
  assert.match(await off('Cash'), /only way to pay in cash/, 'one that is switched off does not count');
});

test('A kind of payment finds the way that is in use, and an old payment finds its own', () => {
  const methods = [{ id: 'a', Name: 'Old wallet', Kind: 'EWallet', Inactive: true }, { id: 'b', Name: 'Wallet', Kind: 'EWallet' }];
  assert.deepEqual(['EWallet', 'a', 'Old wallet', 'b', 'Card'].map((wanted) => findMethod(methods, wanted)?.id), ['b', 'a', 'a', 'b', undefined]);
});

test('The list for sorting says what comes first in words that fit the column', () => {
  assert.deepEqual(['text', undefined, 'date', 'datetime', 'money', 'qty'].map((type) => orderWords({ type }).join(', ')),
    ['A to Z, Z to A', 'A to Z, Z to A', 'earliest first, latest first', 'earliest first, latest first', 'smallest first, largest first', 'smallest first, largest first']);
});
