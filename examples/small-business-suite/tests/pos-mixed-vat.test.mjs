// A sale of goods with VAT and goods without: whatever is taken off or taken back has the VAT of the goods it is taken from.
// The sums in the comments are worked out by hand.
import test from 'node:test';
import assert from 'node:assert/strict';
import { openShop, booksOf, DAY, PEOPLE } from './pos-helper.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { dayReport, ticket } from '../web/parts/pos/reports.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';

const GOODS = { rice: { price: 300, cost: 200, opening: 10, exempt: true }, fan: { price: 1120, cost: 600, opening: 10 }, syrup: { price: 112, cost: 50, opening: 20, medicine: true } };

/** [free of VAT, with VAT before the VAT, VAT] in the day report and in the books. */
async function everywhere(shop, expected) {
  const parts = ({ exempt, vatable, vat }) => [exempt, vatable, vat];
  assert.deepEqual(parts((await dayReport(shop.store, { date: DAY })).vatSummary), expected, 'the day report');
  shop.as('owner');
  await shop.run(till.postDay, { date: DAY });
  shop.as('cashier');
  assert.equal(((await booksOf(shop.store))['2210'] ?? 0) + expected[2], 0, 'the books');
}

async function takeBack(shop, sale, key, qty) {
  const line = (await shop.rows('saleLine', { Sale: sale })).find((row) => row.Item === shop.items[key]);
  return shop.run(till.returnGoods, { sale, reason: 'Broken', approvedBy: shop.staff.Supervisor, lines: [{ line: line.id, qty }], refunds: [{ method: shop.methods.Cash }] });
}

test('An amount off a mixed sale is shared, and only the part of the taxed goods lowers the VAT', async () => {
  const shop = await openShop({ goods: GOODS });
  // 142 off 300 + 1,120 is 30 and 112. Rice 270 is free of VAT. The fan is 1,008: 900 and 108 VAT.
  const { sale } = await shop.sell([shop.line('rice', 1), shop.line('fan', 1)], { discount: { kind: 'Manual', amountOff: 142, reason: 'Regular customer' }, approvedBy: shop.staff.Supervisor });
  await everywhere(shop, [270, 900, 108]);
  assert.equal((await takeBack(shop, sale, 'rice', 1)).refunded, 270);
  await everywhere(shop, [0, 900, 108]);
  assert.equal((await takeBack(shop, sale, 'fan', 1)).refunded, 1008);
  await everywhere(shop, [0, 0, 0]);
});

test('A percent off a mixed sale leaves the VAT of the untaxed goods at nothing', async () => {
  const shop = await openShop({ goods: GOODS });
  await shop.sell([shop.line('rice', 1), shop.line('fan', 1)], { discount: { kind: 'Promo', percentOff: 10, reason: 'Fiesta' }, approvedBy: shop.staff.Supervisor });
  await everywhere(shop, [270, 900, 108]);
});

test('Senior goods brought back take no VAT back, and taxed goods of the same sale take back theirs', async () => {
  const shop = await openShop({ goods: GOODS });
  // Syrup: 1,120 less 120 VAT less 20 percent is 800 without VAT. The fan keeps its 120 VAT.
  const { sale } = await shop.sell([shop.line('syrup', 10), shop.line('fan', 2)], { discount: { kind: 'Senior', id: 'OSCA-1', name: 'Rosa Digal' } });
  await everywhere(shop, [800, 2000, 240]);
  assert.equal((await takeBack(shop, sale, 'syrup', 5)).refunded, 400);
  await everywhere(shop, [400, 2000, 240]);
  assert.equal((await takeBack(shop, sale, 'fan', 1)).refunded, 1120);
  await everywhere(shop, [400, 1000, 120]);
});

test('A shop that registers later speaks of VAT from that day on, and not on the slips from before', async () => {
  const shop = await openShop({ vat: false, goods: { cola: { price: 112, cost: 56, opening: 20 } } });
  const before = await shop.sell([shop.line('cola', 1)]);
  assert.equal((await dayReport(shop.store, { date: DAY })).saysVat, false);
  await shop.run(till.closeShift, { shift: shop.shift, counted: { cash: 1112 } });
  const next = '2026-07-07';
  shop.goTo(next);
  shop.store.user = PEOPLE.owner;
  await saveTaxRates(shop.store, { data: { EffectiveFrom: next, VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' } });
  await shop.open(1112);
  const after = await shop.sell([shop.line('cola', 1)]);
  const said = await Promise.all([before, after].map(async (sale) => { const slip = await ticket(shop.store, { sale: sale.id }); return [slip.saysVat, slip.totals.vat]; }));
  assert.deepEqual(said, [[false, 0], [true, 12]]);
  assert.deepEqual(await Promise.all([DAY, next].map(async (date) => (await dayReport(shop.store, { date })).saysVat)), [false, true]);
});
