// What a delivery, an order, a count and a correction say on their papers, and what a new cost does to a price.
import test from 'node:test';
import assert from 'node:assert/strict';
import { listAll } from '../web/parts/inventory/commands/common.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { costsToCompare } from '../web/parts/inventory/item-costs.mjs';
import { paperName } from '../web/parts/inventory/screens/adjustments.mjs';
import * as data from '../web/parts/inventory/screens/data.mjs';
import { adjustWithNote, postCountWithNote } from '../web/parts/inventory/screens/together.mjs';
import * as price from '../web/parts/hotel/screens/item-price.mjs';
import * as form from '../web/parts/hotel/screens/setup-item-form.mjs';
import { DAY, PEOPLE, openShop, packageDocument, refuses } from './pos-helper.mjs';

const GOODS = { milk: { name: 'Fresh milk 1 liter', price: 120, cost: 96, opening: 10 }, syrup: { name: 'Cane syrup', price: 50, cost: 40 } };
async function shopWith(more = {}) {
  const shop = await openShop({ goods: GOODS, ...more });
  shop.supplier = await shop.add('supplier', { Name: 'Valley Dairy', TermsDays: 0 });
  return shop;
}
const receive = (shop, lines, more = {}) => shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines, ...more });
const linesOf = (shop, receipt) => shop.rows('receiptLine', { Receipt: receipt });

test('A new cost leaves the price as it is and offers the price of the old mark-up', () => {
  const agreed = { Cost: '960', Price: '1200.00', markup: '25', agreedCost: '960', isNew: false, byMarkup: false };
  const typed = { ...agreed, ...price.typedCost(agreed, '500') };
  assert.equal(typed.Price, '1200.00');
  assert.equal(Number(typed.markup), 140);
  const offer = price.sameMarkup({ agreedCost: typed.agreedCost, cost: '500', price: typed.Price });
  assert.equal(Number(offer.price), 625);
  assert.equal(price.sameMarkup({ agreedCost: '960', cost: '960', price: '1200.00' }), null);
});

test('A new item whose price is made from a mark-up follows the cost, because nobody agreed a price yet', () => {
  let item = { Cost: '100', Price: '', markup: '', agreedCost: '100', isNew: true, byMarkup: false };
  item = { ...item, ...price.typedMarkup(item, '20') };
  assert.equal(Number(item.Price), 120);
  assert.equal(Number({ ...item, ...price.typedCost(item, '200') }.Price), 240);
});

test('A delivery at another cost changes neither the cost nor the price of the item, and says what the mark-up is now', async () => {
  const { newCosts } = await import('../web/parts/inventory/screens/new-costs.mjs');
  const shop = await shopWith();
  const { id } = await receive(shop, [shop.line('milk', 5, { unitCost: 60, amountOff: 50 })]);
  const { receipt } = await data.readReceiptWithBacks(shop.store, id);
  const rows = newCosts(receipt, await costsToCompare(shop.store, receipt));
  assert.equal(rows.length, 1);
  assert.deepEqual([rows[0].cost, rows[0].price, Number(rows[0].markup), Number(rows[0].otherPrice)], [50, 120, 140, 62.5]);
  const milk = await shop.entry(shop.items.milk);
  assert.deepEqual([milk.Cost, milk.Price], [96, 120]);
});

test('The units of a list hold each unit once, and typing "pack" does not lead with "pack of 10"', () => {
  const names = form.unitNames(['piece', 'can', 'Can', ' sachet ', 'pack of 10', '']);
  assert.deepEqual(names, ['piece', 'can', 'sachet', 'pack of 10']);
  const words = (typed) => form.unitChoices(names, typed).map((choice) => choice.id);
  assert.equal(words('pack')[0], 'pack');
  assert.ok(words('pack').includes('pack of 10'));
  assert.equal(words('sac').at(-1), 'sachet');
});

test('A delivery line keeps its lot number and expiry date, and what goes back to the supplier has them too', async () => {
  const shop = await shopWith();
  const { id } = await receive(shop, [shop.line('milk', 5, { unitCost: 96, lot: ' L-77 ', expiresOn: '2026-08-01' }), shop.line('milk', 3, { unitCost: 96, lot: 'L-78', expiresOn: '2026-07-10' }), shop.line('syrup', 1, { unitCost: 40 })]);
  const lines = await linesOf(shop, id);
  assert.equal(lines.length, 3);
  assert.deepEqual(lines.map((line) => `${line.Lot} ${line.ExpiresOn}`).sort(), ['L-77 2026-08-01', 'L-78 2026-07-10', 'undefined undefined']);
  const first = lines.find((line) => line.Lot === 'L-77');
  const back = await shop.as('owner').run(stock.returnToSupplier, { receipt: id, reason: 'Leaking', lines: [{ line: first.id, qty: 2 }] });
  assert.deepEqual((await linesOf(shop, back.id)).map((line) => [line.Lot, line.ExpiresOn, line.Qty]), [['L-77', '2026-08-01', -2]]);

  const { rows } = await data.readExpiry(shop.store, DAY);
  assert.deepEqual(rows.map((row) => [row.lot, row.days, row.qty, row.onHand]), [['L-78', 4, 3, 16], ['L-77', 26, 3, 16]], 'the first to expire on top, less what went back');
});

test('Goods delivered now with a date long past are on the list, and goods that came and expired long ago are not', async () => {
  const shop = await shopWith();
  await receive(shop, [shop.line('milk', 5, { unitCost: 96, lot: 'OLD-NOW', expiresOn: '2020-01-10' }), shop.line('milk', 3, { unitCost: 96, lot: 'GOOD', expiresOn: '2099-01-10' })]);
  const lotsOn = async (day) => (await data.readExpiry(shop.store, day)).rows.map((row) => row.lot);
  assert.deepEqual(await lotsOn(DAY), ['OLD-NOW', 'GOOD']);
  assert.deepEqual(await lotsOn('2030-01-10'), ['GOOD']);
});

test('An expiry date that is no day of the calendar is refused, in the program and by the rules of the store', async () => {
  const shop = await shopWith();
  await refuses(receive(shop, [shop.line('milk', 5, { unitCost: 96, expiresOn: '2026-02-31' })]), /expiry date of Fresh milk 1 liter is not a date/);
  assert.equal((await shop.rows('receipt')).length, 0);
  const wrong = async (store, input, ctx) => {
    const made = await stock.receiveDelivery(store, input, ctx);
    made.steps.find((step) => step.contentType === 'receiptLine').data.ExpiresOn = 'soon';
    return made;
  };
  await refuses(shop.as('clerk').run(wrong, { supplier: shop.supplier, lines: [shop.line('milk', 5, { unitCost: 96 })] }), /expiry date/i);
});

test('The project or site of an order goes with the delivery made from it', async () => {
  const shop = await shopWith();
  shop.as('owner');
  const { id } = await shop.run(stock.createOrder, { supplier: shop.supplier, location: shop.place, boughtFor: ' Reyes house ', lines: [shop.line('milk', 4, { unitCost: 96 })] });
  await shop.run(stock.approveOrder, { order: id, approvedBy: shop.staff.Owner });
  assert.equal((await shop.entry(id)).BoughtFor, 'Reyes house');
  const [line] = await shop.rows('purchaseLine', { Order: id });
  const delivery = await receive(shop, [{ orderLine: line.id, item: shop.items.milk, qty: 4, unitCost: 96 }], { order: id });
  assert.equal((await shop.entry(delivery.id)).BoughtFor, 'Reyes house');
});

test('A correction has a number of its own in the list, and its paper says who made it', async () => {
  const shop = await shopWith();
  shop.as('supervisor');
  await shop.run(adjustWithNote, { location: shop.place, reason: 'Damaged', note: 'Fell', lines: [{ item: shop.items.milk, qty: -1 }] });
  await shop.run(adjustWithNote, { location: shop.place, reason: 'Expired', lines: [{ item: shop.items.milk, qty: -2 }] });
  const papers = await shop.rows('stockCorrection');
  assert.equal(papers.length, 2);
  const { lines } = await data.readAdjustments(shop.store, { from: DAY, to: DAY });
  const corrected = lines.filter((row) => row.kind === 'Adjust');
  assert.equal(corrected.length, 2);
  assert.deepEqual(corrected.map((row) => row.number).sort(), papers.map((paper) => paper.Number).sort());
  assert.ok(corrected.every((row) => /^AJ-/.test(row.number)));
  const staff = await listAll(shop.store, 'staff');
  assert.deepEqual([...new Set(corrected.map((row) => row.person))], [staff.find((row) => row.id === shop.staff.Supervisor).Name]);
});

test('A correction from before the numbers is still in the list, known by its time', async () => {
  const before = packageDocument('shop');
  assert.ok(before.contentTypes.stockCorrection && before.numbering.stockCorrection);
  delete before.contentTypes.stockCorrection;
  delete before.numbering.stockCorrection;
  const shop = await shopWith({ document: before });
  shop.as('supervisor');
  await shop.run(adjustWithNote, { location: shop.place, reason: 'Damaged', note: 'Fell', lines: [{ item: shop.items.milk, qty: -1 }] });
  const { lines } = await data.readAdjustments(shop.store, { from: DAY, to: DAY });
  const corrected = lines.filter((row) => row.kind === 'Adjust');
  assert.equal(corrected.length, 1);
  assert.equal(corrected[0].number, '');
  assert.match(paperName(corrected[0]), /^Correction, \d+:\d\d [AP]M$/);
  assert.match(corrected[0].note, /Fell/);
});

test('A correction paper cannot be borrowed by a movement of another place, day or reason', async () => {
  const shop = await shopWith();
  shop.as('supervisor');
  await shop.run(stock.adjustStock, { location: shop.place, reason: 'Damaged', lines: [{ item: shop.items.milk, qty: -1 }] });
  const [move] = await shop.rows('stockMove', { Kind: 'Adjust' });
  const { id, state, ...rest } = move;
  assert.ok(rest.SourceId, 'the movement names its paper');
  const { create } = await import('../web/parts/inventory/commands/common.mjs');
  const again = create('stockMove', shop.luck.id(), { ...rest, Reason: 'Expired', Qty: -1 });
  await refuses(shop.store.batch([again]), /correction/i);
});

test('The paper of a count names who posted it, and says the note once', async () => {
  const shop = await shopWith();
  const { id: count } = await shop.as('clerk').run(stock.recordCount, { location: shop.place, note: 'Front shelf', lines: [{ item: shop.items.milk, counted: 8 }] });
  shop.as('supervisor');
  await shop.run(postCountWithNote, { count, why: 'Front shelf, two leaked' });
  const staff = await listAll(shop.store, 'staff');
  const posting = await data.readPosting(shop.store, { ...(await shop.entry(count)), id: count }, staff);
  assert.equal(posting.by, staff.find((row) => row.id === shop.staff.Supervisor).Name);
  assert.equal(posting.note, 'Front shelf, two leaked');
  const { lines } = await data.readAdjustments(shop.store, { from: DAY, to: DAY });
  const listed = lines.filter((row) => row.kind === 'Count');
  assert.equal(listed.length, 1);
  assert.equal(listed[0].note, 'Front shelf, two leaked');
  assert.equal(listed[0].poster, posting.by);
  assert.equal(listed[0].counter, '', 'who posted is not said to have counted');
});

test('An item that never had stock stands in the stock list and in the movement of the stock with 0', async () => {
  const shop = await shopWith();
  shop.store.user = PEOPLE.owner;
  const { rows } = await data.stockMovement(shop.store, { from: DAY, to: DAY });
  const syrup = rows.filter((row) => row.id === shop.items.syrup);
  assert.equal(syrup.length, 1);
  assert.deepEqual([syrup[0].start, syrup[0].end, syrup[0].moves], [0, 0, 0]);
  const list = await data.readStock(shop.store, {});
  assert.equal(list.rows.find((row) => row.id === shop.items.syrup)?.here, 0);
});
