// Goods sold by weight, from 0.001 to 3 kilos, with each kind of discount, and brought back. What the till works out, its own rules must take.
// It takes every 23rd gram. WEIGHT_STEP=1 tries every one of them (about 20 seconds for each price and discount), WEIGHT_PRICES other prices.
import test from 'node:test';
import assert from 'node:assert/strict';
import { priceTicket } from '../web/parts/pos/commands/pricing.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { PEOPLE, openShop } from './pos-helper.mjs';

const STEP = Number(process.env.WEIGHT_STEP ?? 23);
const WEIGHTS = Array.from({ length: Math.floor(3000 / STEP) }, (_, index) => ((index + 1) * STEP) / 1000);
const ON_A_TICKET = 30;
const PRICES = (process.env.WEIGHT_PRICES ?? '77.77,89.99').split(',').map(Number);
const agreed = (shop) => ({ approvedBy: shop.staff.Supervisor });
const KINDS = {
  senior: () => ({ discount: { kind: 'Senior', id: `S-${crypto.randomUUID()}`, name: 'Lola' } }),
  PWD: () => ({ discount: { kind: 'PWD', id: `P-${crypto.randomUUID()}`, name: 'Ben' } }),
  percent: (shop) => ({ discount: { kind: 'Promo', percentOff: 12.5, reason: 'Anniversary' }, ...agreed(shop) }),
  amount: (shop) => ({ discount: { kind: 'Manual', amountOff: 9.99, reason: 'Bruised' }, ...agreed(shop) }),
  'lower price': (shop) => ({ line: { price: 71.35, priceReason: 'Old stock' }, ...agreed(shop) }),
  'percent on the line': (shop) => ({ line: { percentOff: 5, priceReason: 'Old stock' }, ...agreed(shop) }),
};

const inTickets = (weights) => Array.from({ length: Math.ceil(weights.length / ON_A_TICKET) }, (_, n) => weights.slice(n * ON_A_TICKET, (n + 1) * ON_A_TICKET));

async function shopFor(price) {
  const shop = await openShop({ goods: { sugar: { price, basic: true, service: true } } });
  const [settings] = await shop.rows('shopSetting');
  shop.store.user = PEOPLE.owner;
  await shop.store.update(settings.id, { ...(await shop.store.get(settings.id)).data, BasicWeeklyCap: 1000000 });
  return shop;
}

/** Sells the weights on one ticket. When it is refused each weight is tried alone, to name the ones that are not taken. */
async function sellAll(shop, weights, kind) {
  const sell = (many) => {
    const { line, ...more } = KINDS[kind](shop);
    return shop.sell(many.map((qty) => shop.line('sugar', qty, line)), more);
  };
  try {
    return { sale: (await sell(weights)).id, refused: [] };
  } catch {
    const refused = [];
    for (const qty of weights) await sell([qty]).catch((error) => refused.push(`${qty}: ${error.message}`));
    return { refused };
  }
}

async function bringBack(shop, sale, part) {
  const lines = (await shop.rows('saleLine', { Sale: sale })).filter((line) => part(line) > 0).map((line) => ({ line: line.id, qty: part(line) }));
  return shop.run(till.returnGoods, { sale, lines, reason: 'Not fresh', refunds: shop.cash(), ...agreed(shop) });
}

const third = (line) => Math.floor(line.Qty * 1000 / 3) / 1000;
const rest = (line) => Math.round((line.Qty - third(line)) * 1000) / 1000;

for (const price of PRICES) {
  for (const kind of Object.keys(KINDS)) {
    test(`Goods by weight at ${price} are sold and brought back in two parts, with: ${kind}`, async () => {
      const refused = [];
      let returned = 0;
      for (const weights of inTickets(WEIGHTS)) {
        const shop = await shopFor(price);
        const { sale, refused: some } = await sellAll(shop, weights, kind);
        refused.push(...some);
        if (!sale) continue;
        await bringBack(shop, sale, third);
        await bringBack(shop, sale, rest);
        returned += (await shop.entry(sale)).state === 'Returned' ? weights.length : 0;
      }
      assert.deepEqual(refused.slice(0, 3), [], `${refused.length} of ${WEIGHTS.length} weights refused`);
      assert.ok(WEIGHTS.length >= 100);
      assert.equal(returned, WEIGHTS.length);
    });
  }
}

test('The approval a ticket asks for is what its lines are reduced by', async () => {
  const shop = await openShop({ goods: { fish: { price: 89.99, service: true } } });
  const { cut, lines } = await priceTicket(shop.store, { lines: [shop.line('fish', 0.25)], discount: { kind: 'Promo', percentOff: 5, reason: 'x' } }, shop.ctx());
  assert.equal(lines.length, 1);
  assert.equal(cut.toString(), '1.12');
});
