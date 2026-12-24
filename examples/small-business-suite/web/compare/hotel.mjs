// Each case gives the same facts to the earlier method and to this suite. `price` works out a folio line with the package's own formulas.
import { dec } from '../engine/decimal.mjs';
import * as earlier from './earlier.mjs';

const line = (unitPrice, more = {}) => ({
  Kind: 'Room', Description: 'Room', Qty: 1, UnitPrice: unitPrice, PriceIncludesVat: true, VatRate: 0.12, ServiceRate: 0, ...more,
});
const senior = (entitled, people, more = {}) => ({
  DiscountKind: 'Senior', DiscountRate: 0.2, RemovesVat: true, Entitled: entitled, People: people, DiscountIds: 'sample', ...more,
});

export const REASONS = {
  shared: 'Only the share of the senior gets the discount. The other guests pay the full price for theirs. A setting can give it on the whole room.',
  vatOut: 'The sale to the senior is free of VAT, so VAT comes out first and the 20 percent is taken from what is left.',
  vatShown: 'A discounted senior room holds no VAT, so none is shown.',
  better: 'The senior and promo discounts are not added together. The guest gets the better one.',
  floor: 'A discount can bring a charge down to zero and no lower.',
  rounding: 'Rounded once a line, half a centavo upward. The earlier program could cut the extra digits off.',
  same: 'Same rule, same result.',
};

export const priceCases = [
  { id: 'room-plain', given: 'Room 1,120.00, no discount: VAT inside', now: (p) => p(line(1120)).VatAmount, before: () => earlier.vatInsideBill({ total: 1120 }), reason: 'same' },
  { id: 'senior-alone-room', given: 'Room 1,120.00, one senior alone, discount given on the room', now: (p) => p(line(1120, senior(1, 1))).LineTotal, before: () => earlier.seniorPerRoom({ price: 1120 }), reason: 'same' },
  { id: 'senior-alone-bill', given: 'Room 1,120.00, one senior alone, discount given on the whole bill', now: (p) => p(line(1120, senior(1, 1))).LineTotal, before: () => earlier.seniorOffWholeBill({ total: 1120, seniors: 1, guests: 1 }), reason: 'vatOut' },
  { id: 'senior-alone-till', given: '1,120.00 with one senior alone, the way the till worked it', now: (p) => p(line(1120, senior(1, 1))).LineTotal, before: () => earlier.percentOffShelfPrice({ price: 1120 }), reason: 'vatOut' },
  { id: 'senior-of-two-room', given: 'Room 1,120.00, one senior of two guests, discount on the room', now: (p) => p(line(1120, senior(1, 2))).LineTotal, before: () => earlier.seniorPerRoom({ price: 1120 }), reason: 'shared' },
  { id: 'senior-of-two-bill', given: 'Room 1,120.00, one senior of two guests, discount on the whole bill', now: (p) => p(line(1120, senior(1, 2))).LineTotal, before: () => earlier.seniorOffWholeBill({ total: 1120, seniors: 1, guests: 2 }), reason: 'vatOut' },
  { id: 'senior-of-three-bill', given: 'Room 1,120.00, one senior of three guests, discount on the whole bill', now: (p) => p(line(1120, senior(1, 3))).LineTotal, before: () => earlier.seniorOffWholeBill({ total: 1120, seniors: 1, guests: 3 }), reason: 'vatOut' },
  { id: 'senior-odd-price', given: 'Room 999.00, one senior alone, discount on the room', now: (p) => p(line(999, senior(1, 1))).LineTotal, before: () => earlier.seniorPerRoom({ price: 999 }), reason: 'same' },
  { id: 'senior-vat-line', given: 'VAT shown on the bill for that 1,120.00 senior room', now: (p) => p(line(1120, senior(1, 1))).VatAmount, before: () => earlier.vatInsideBill({ total: 800 }), reason: 'vatShown' },
  {
    id: 'senior-and-promo', given: 'Room 1,120.00, senior alone, and a 112.00 promo on the bill',
    now: (p) => dec(p(line(1120, senior(1, 1))).LineTotal).cmp(dec(p(line(1120, { DiscountKind: 'Promo', AmountOff: 112 })).LineTotal)) < 0
      ? p(line(1120, senior(1, 1))).LineTotal : p(line(1120, { DiscountKind: 'Promo', AmountOff: 112 })).LineTotal,
    before: () => earlier.seniorOffWholeBill({ total: 1120, general: 112, seniors: 1, guests: 1 }), reason: 'vatOut',
  },
  {
    id: 'promo-beats-senior', given: 'Room 1,500.00, senior alone, promo of 30 percent also offered; staff picked the senior discount',
    now: (p) => p(line(1500, { DiscountKind: 'Promo', PercentOff: 30 })).LineTotal, before: () => earlier.seniorPerRoom({ price: 1500 }), reason: 'better',
  },
  { id: 'promo-percent', given: 'Room 1,235.55 less 5 percent', now: (p) => p(line(1235.55, { DiscountKind: 'Promo', PercentOff: 5 })).LineTotal, before: () => earlier.generalOffRoom({ price: 1235.55, percent: 5 }), reason: 'same' },
  { id: 'promo-both', given: 'Room 1,500.00 less 10 percent, then less 50.00', now: (p) => p(line(1500, { DiscountKind: 'Promo', PercentOff: 10, AmountOff: 50 })).LineTotal, before: () => earlier.generalOffRoom({ price: 1500, percent: 10, amount: 50 }), reason: 'same' },
  { id: 'promo-too-big', given: 'Room 400.00 less 500.00', now: (p) => p(line(400, { DiscountKind: 'Manual', AmountOff: 500 })).LineTotal, before: () => earlier.generalOffRoom({ price: 400, amount: 500 }), reason: 'floor' },
];

export function comparePrices(price) {
  return priceCases.map(({ id, given, now, before, reason }) => {
    const [a, b] = [dec(before()), dec(now(price))];
    return { id, given, earlier: a.toFixed(2), suite: b.toFixed(2), difference: b.sub(a).toFixed(2), same: a.eq(b), reason: REASONS[reason], sameRule: reason === 'same' };
  });
}
