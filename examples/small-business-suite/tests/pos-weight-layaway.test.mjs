// Goods by weight with three decimals, through the whole life of a layaway and through every other movement. A quantity is never rounded like money.
// The weights come from dice. WEIGHT_SEED=5 takes others, WEIGHT_ROUNDS=200 more of them.
import test from 'node:test';
import assert from 'node:assert/strict';
import { dice } from '../web/demo/shop.mjs';
import { dec } from '../web/engine/decimal.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { stockOnHand } from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { openShop } from './pos-helper.mjs';

const ROUNDS = Number(process.env.WEIGHT_ROUNDS ?? 12);
const luck = dice(Number(process.env.WEIGHT_SEED ?? 11));
/** From 1 gram to 5 kilos, and never a weight that two decimals can hold. */
const weight = () => (luck.whole(0, 499) * 10 + luck.whole(1, 9)) / 1000;
const plus = (...all) => all.reduce((sum, one) => sum.add(dec(one)), dec(0)).toNumber();

const rice = { price: 53.75, cost: 41.2, unit: 'kilo', opening: 60 };

async function shopWithRice(more = {}) {
  const shop = await openShop({ goods: { rice, ...more }, openingCash: 100000 });
  return { shop, customer: await shop.add('customer', { LastName: 'Pacatang' }) };
}

const riceOf = async (shop) => {
  const [row] = (await stockOnHand(shop.store)).rows.filter((one) => one.item === shop.items.rice);
  return { qty: row.qty, reserved: row.reserved };
};

test('2.755 kilo is put aside when 60 are on hand, and the reservation holds exactly that', async () => {
  const { shop, customer } = await shopWithRice();
  const { id } = await shop.run(till.startLayaway, { customer, lines: [shop.line('rice', 2.755)], deposit: shop.pay('Cash', 50) });
  const reserved = await shop.rows('reservation', { Sale: id });
  assert.deepEqual(reserved.map((row) => row.Qty), [2.755]);
  assert.equal((await shop.entry(id)).Basket.lines[0].pieces, 2.755);
  assert.deepEqual(await riceOf(shop), { qty: 60, reserved: 2.755 });
});

test('A layaway by weight is started, paid in part, and finished or cancelled, and the stock agrees at every step', async () => {
  const { shop, customer } = await shopWithRice();
  let [onHand, finished, cancelled] = [60, 0, 0];
  for (let round = 0; round < ROUNDS; round++) {
    const [one, two] = [weight(), weight()];
    const held = await shop.run(till.startLayaway, { customer, lines: [shop.line('rice', one), shop.line('rice', two)], deposit: shop.pay('Cash', 0.05) });
    assert.deepEqual(await riceOf(shop), { qty: onHand, reserved: plus(one, two) }, `${one} and ${two} put aside`);
    if (held.left > 0.05) await shop.run(till.addLayawayDeposit, { sale: held.id, ...shop.pay('Cash', 0.05) });
    if (round % 2 === 0) {
      await shop.run(till.releaseLayaway, { sale: held.id, payments: shop.cash() });
      onHand = plus(onHand, -one, -two);
      finished++;
    } else {
      await shop.run(till.cancelLayaway, { sale: held.id, reason: 'No longer needed', approvedBy: shop.staff.Owner, refunds: shop.cash() });
      cancelled++;
    }
    assert.deepEqual(await riceOf(shop), { qty: onHand, reserved: 0 }, `${one} and ${two} after the end`);
    if (onHand < 12) {
      await shop.as('owner').run(stock.adjustStock, { reason: 'Other', note: 'New sacks', lines: [{ item: shop.items.rice, qty: 40 }] });
      shop.as('cashier');
      onHand = plus(onHand, 40);
    }
  }
  assert.ok(finished > 0 && cancelled > 0);
});

test('What a layaway holds can be sold to nobody else, to the gram', async () => {
  const { shop, customer } = await shopWithRice();
  await shop.run(till.startLayaway, { customer, lines: [shop.line('rice', 2.755)] });
  await assert.rejects(shop.sell([shop.line('rice', 57.246)]), /put aside for a layaway/);
  await shop.sell([shop.line('rice', 57.245)]);
  assert.deepEqual(await riceOf(shop), { qty: 2.755, reserved: 2.755 });
});

test('A sack of 12.345 kilo is put aside as the kilos it holds', async () => {
  const { shop, customer } = await shopWithRice({ corn: { price: 30, cost: 20, unit: 'kilo', opening: 60, units: [{ name: 'sack', factor: 12.345, price: 350 }] } });
  const { id } = await shop.run(till.startLayaway, { customer, lines: [shop.line('corn', 3, { unit: 'sack' })] });
  assert.deepEqual((await shop.rows('reservation', { Sale: id })).map((row) => row.Qty), [37.035]);
  await shop.run(till.releaseLayaway, { sale: id, payments: shop.cash() });
  assert.equal((await shop.onHand('corn')).qty, 22.965);
});

test('Held tickets, returns in parts, transfers, counts, corrections and packs keep all three decimals', async () => {
  const { shop } = await shopWithRice({ sack: { price: 700, cost: 500, opening: 4 } });
  let onHand = 60;
  for (let round = 0; round < ROUNDS / 2; round++) {
    const [sold, moved, counted] = [plus(weight(), 0.02), weight(), plus(20, weight())];
    const parked = await shop.run(till.parkTicket, { label: `Lola ${round}`, lines: [shop.line('rice', sold)] });
    assert.equal((await shop.entry(parked.id)).Basket.lines[0].pieces, sold);
    const { id } = await shop.sell(undefined, { ticket: parked.id });
    const [line] = await shop.rows('saleLine', { Sale: id });
    const part = 0.013;
    for (const qty of [part, plus(sold, -part)]) await shop.run(till.returnGoods, { sale: id, lines: [{ line: line.id, qty }], reason: 'Not fresh', refunds: shop.cash(), approvedBy: shop.staff.Supervisor });
    assert.equal((await shop.onHand('rice')).qty, onHand, `${sold} sold and brought back in two parts`);

    shop.as('owner');
    await shop.run(stock.transferStock, { from: shop.place, to: shop.warehouse, lines: [shop.line('rice', moved)] });
    assert.equal((await shop.onHand('rice')).qty, plus(onHand, -moved));
    const count = await shop.run(stock.recordCount, { lines: [{ item: shop.items.rice, counted }] });
    await shop.run(stock.postCount, { count: count.id });
    assert.equal((await shop.onHand('rice')).qty, counted);
    onHand = 60;
    await shop.run(stock.adjustStock, { reason: 'Other', note: 'New sacks', lines: [{ item: shop.items.rice, newQty: onHand }] });
    shop.as('cashier');
  }
  shop.as('owner');
  const pack = await shop.run(stock.addPack, { item: shop.items.sack, holds: shop.items.rice, factor: 12.345 });
  await shop.run(stock.openPack, { pack: pack.id, packs: 3 });
  assert.equal((await shop.onHand('rice')).qty, 97.035);
});
