// What a person reads when a number in a stock command is below zero, far too large, or not a number. The words come from the command, before anything is sent.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { openShop } from './pos-helper.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';

const GOODS = { soap: { price: 150, cost: 100, opening: 100 }, can: { price: 20, cost: 10, opening: 48 }, case: { price: 450, cost: 240, opening: 5 } };

/** Each number a person types: the command, how the typed value goes into it, the field, what is said below zero, and the highest value. */
async function typedNumbers() {
  const shop = await openShop({ goods: GOODS });
  shop.as('owner');
  const { id: supplier } = await shop.run(stock.addSupplier, { name: 'Wholesaler' });
  const { id: pack } = await shop.run(stock.addPack, { item: shop.items.case, holds: shop.items.can, factor: 24 });
  const [bank] = (await shop.rows('payMethod')).filter((row) => row.Kind === 'BankTransfer');
  let count = 0;
  const item = (more) => ({ code: `W-${++count}`, name: `Wax ${count}`, unit: 'piece', price: 10, cost: 5, ...more });
  const goods = (more) => ({ supplier, location: shop.place, lines: [shop.line('soap', 1, { unitCost: 100, ...more })] });
  const moved = (more) => ({ reason: 'Found', location: shop.place, lines: [shop.line('soap', 1, more)] });
  const [cost, price, qty] = [/A cost cannot be below zero/, /A price .*cannot be below zero/, /must be more than zero/];
  const [MILLION, TEN_MILLION, STOCK] = ['1,000,000', '10,000,000', '100,000,000'];
  return { shop, rows: [
    [stock.addItem, (cost) => item({ cost }), 'cost', cost, TEN_MILLION],
    [stock.addItem, (price) => item({ price }), 'price', price, TEN_MILLION],
    [stock.addItem, (qty) => item({ opening: { location: shop.place, qty } }), 'opening', qty, STOCK],
    [stock.addItem, (factor) => item({ units: [{ name: 'box', factor, price: 5 }] }), 'units', qty, MILLION],
    [stock.addItem, (price) => item({ units: [{ name: 'box', factor: 12, price }] }), 'units', price, TEN_MILLION],
    [stock.addPack, (factor) => ({ item: shop.items.soap, holds: shop.items.can, factor }), 'factor', qty, MILLION],
    [stock.openPack, (packs) => ({ pack, packs, location: shop.place }), 'packs', qty, MILLION],
    [stock.setPrice, (cost) => ({ item: shop.items.soap, cost, price: 150 }), 'cost', cost, TEN_MILLION],
    [stock.setPrice, (price) => ({ item: shop.items.soap, price }), 'price', price, TEN_MILLION],
    [stock.setPrice, (markup) => ({ item: shop.items.can, markup }), 'markup', /A mark-up cannot be below zero/, '100,000'],
    [stock.suggestPrice, (price) => ({ item: shop.items.soap, price }), 'price', price, TEN_MILLION],
    [stock.adjustStock, (unitCost) => moved({ unitCost }), 'unitCost', cost, TEN_MILLION],
    [stock.adjustStock, (newQty) => moved({ newQty }), 'newQty', qty, STOCK],
    [stock.adjustStock, (typed) => moved({ qty: typed }), 'qty', null, STOCK],
    [stock.issueStock, (typed) => ({ location: shop.place, lines: [shop.line('soap', typed)] }), 'qty', qty, STOCK],
    [stock.recordCount, (counted) => ({ location: shop.place, lines: [{ item: shop.items.soap, counted }] }), 'counted', qty, STOCK],
    [stock.createOrder, (unitCost) => goods({ unitCost }), 'unitCost', cost, TEN_MILLION],
    [stock.createOrder, (typed) => goods({ qty: typed }), 'qty', qty, MILLION],
    [stock.createOrder, (termsDays) => ({ ...goods(), termsDays }), 'termsDays', /The days to pay cannot be below zero/, '3,650'],
    [stock.receiveDelivery, (unitCost) => goods({ unitCost }), 'unitCost', cost, TEN_MILLION],
    [stock.receiveDelivery, (typed) => goods({ qty: typed }), 'qty', qty, MILLION],
    [stock.receiveDelivery, (amountOff) => goods({ qty: 2, unitCost: '10,000,000', amountOff }), 'amountOff', /The discount cannot be below zero/, TEN_MILLION],
    [stock.receiveDelivery, (termsDays) => ({ ...goods(), termsDays }), 'termsDays', /The days to pay cannot be below zero/, '3,650'],
    [stock.addSupplier, (termsDays) => ({ name: 'Ice man', termsDays }), 'termsDays', /The days to pay cannot be below zero/, '3,650'],
    [stock.paySupplier, (amount) => ({ supplier, method: bank.id, amount, reference: 'R-1', advance: true }), 'amount', qty, STOCK],
  ] };
}

const saidBy = (work, name) => work.then(() => assert.fail(`${name}: nothing was said`), (error) => error);

for (const [what, value, wordsOf] of [
  ['below zero', '-1', ([, , , below]) => below],
  ['far too large', '100,000,000,000,000', ([, , , , most]) => new RegExp(`cannot be more than ${most}[ .]`)],
  ['no number', 'ten', () => /is not a number/],
]) {
  test(`a number that is ${what} is told in plain words at its own field`, async () => {
    const { shop, rows } = await typedNumbers();
    assert.equal(rows.length, 25);
    const send = shop.store.batch;
    for (const row of rows) {
      const [command, input, field] = row;
      const words = wordsOf(row);
      const name = `${field} in row ${rows.indexOf(row)}`;
      if (!words) continue;
      shop.store.batch = () => assert.fail(`${name} was sent`);
      const error = await saidBy(shop.run(command, input(value)), name);
      assert.match(error.message, words, name);
      assert.equal(error.field, field, name);
      shop.store.batch = send;
    }
  });
}

test('the highest values themselves are taken', async () => {
  const { shop, rows } = await typedNumbers();
  let taken = 0;
  for (const [index, [command, input, field, , most]] of rows.entries()) {
    if (command === stock.issueStock || command === stock.openPack) continue;
    await shop.run(command, input(field === 'newQty' ? '99,000,000' : most)).catch((error) => assert.fail(`${field} in row ${index}: ${error.message}`));
    taken++;
  }
  assert.equal(taken, 23);
});

test('a price has two decimals and a cost four', async () => {
  const { shop, rows } = await typedNumbers();
  const priced = rows.filter(([command, , field]) => command === stock.addItem && ['cost', 'price'].includes(field));
  assert.equal(priced.length, 2);
  for (const [command, input, field] of priced) await assert.rejects(shop.run(command, input('1.23456')), field === 'cost' ? /The cost can have only four decimals/ : /The price can have only two decimals/);
});
