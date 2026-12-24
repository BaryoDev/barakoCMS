// Which of the possible faults explain a difference. A model gives the figure with some of the faults on: all of them give the earlier figure, and
// none the figure of the suite. The causes named together always give the earlier figure, so nothing of the difference is left over.
import { dec } from '../../engine/decimal.mjs';
import { unrounded } from './hotel-causes-figures.mjs';

/** From what usually matters most to what is only centavos. After the largest cause the others are told in this order. */
const ORDER = [
  'chargesMissing', 'seniorsMissing', 'monthEnd', 'missingShift', 'cashReceived', 'incomeByCharge', 'salesByDay', 'revenueByNight', 'unsettledToo', 'everyBooking', 'midnightTwice', 'contractWhole',
  'cashApart', 'chequeAmount', 'itemsApart', 'removedToo', 'afterMidnight', 'equalRows', 'accountsToo', 'countNotMoney', 'seniorAtOnce', 'noGuests', 'tooManySeniors', 'afterDiscounts', 'wholeBill',
  'settleRule', 'discountOnce', 'lawCovers', 'better', 'floor', 'discountKind', 'vatOut', 'vatApart', 'vatOfSenior', 'vatOfDeduction', 'priceAgreed', 'extraBedsToo', 'lawExtras', 'notOnDeduction', 'lastDiscount',
  'amountPerCharge', 'discountNotPaid', 'oncePerNight', 'discountByNight', 'depositOnce', 'creditSales', 'openToo', 'rowsOneByOne', 'onlyWhatIsOnAccount', 'cardOnePrice',
  'cardExtras', 'paymentsOneByOne', 'nothingIsNoEntry', 'qtyAboveZero', 'daysAreNights', 'vatOfSale', 'twoDecimals', 'perCharge', 'roundedOnce', 'taxEach', 'rounding', 'halfCentavo',
];
const ONLY_CENTAVOS = new Set(['perCharge', 'roundedOnce', 'taxEach', 'rounding', 'halfCentavo']);

/**
 * When the discount by law is refused or not worked out at all, how it would have been worked out is no cause. A discount comes off twice only
 * where the one by law was not worked out. On a balance before discounts, the size of a discount matters only for the discount by law.
 */
const WITHOUT_LAW = ['seniorAtOnce', 'noGuests', 'tooManySeniors'];
const OF_LAW = ['better', 'lawCovers', 'vatOut', 'vatOfSenior', 'vatOfDeduction'];
const goTogether = (ids) => {
  const has = (list) => list.some((id) => ids.includes(id));
  if (ids.filter((id) => WITHOUT_LAW.includes(id)).length > 1 || (has(['rounding']) && ids.filter((id) => ONLY_CENTAVOS.has(id)).length > 1)) return false;
  if (has(['afterDiscounts']) && has(['floor', 'discountKind', 'notOnDeduction']) && !has(['better', 'tooManySeniors', 'lawCovers'])) return false;
  return !((has(WITHOUT_LAW) || has(['discountOnce'])) && has(OF_LAW)) && !(has(['discountOnce']) && has(['tooManySeniors']));
};

const LARGEST = 1e12;
const isExact = (value) => value?.coef !== undefined;
const cents = (value) => dec(value).round(2);
/** An exact figure turns itself into a number before a replacer sees it, so it is read from the object that holds it. */
export const asText = (value) => JSON.stringify([value], function toCentavos(key, one) {
  return isExact(this[key]) ? cents(this[key]).toFixed(2) : one;
});
const isSame = (a, b) => asText(a) === asText(b);
const sumOf = (value) => (Array.isArray(value) && value.length > 0 && value.every(isExact) ? value.reduce((sum, one) => sum.add(one)) : value);

/** How far apart two figures are, with its sign, or null when they have none, as with rows or a yes and a no. */
function apart(a, b) {
  const [one, other] = [sumOf(a), sumOf(b)];
  if (isExact(one) && isExact(other)) return one.sub(other).toNumber();
  return isSame(a, b) ? 0 : null;
}

const isRow = (value) => value && typeof value === 'object' && !isExact(value);
/** Every number in a figure or in rows, as [place, number]. Rows are told apart by what stands first in them. */
const cellsOf = (value, name = '') => {
  if (isExact(value)) return [[name, value.toNumber()]];
  if (value && typeof value === 'object') return Object.entries(value).flatMap(([key, one]) => cellsOf(one, `${name}|${Array.isArray(value) && isRow(one) ? Object.values(one)[0] : key}`));
  return [[name, typeof value === 'number' ? value : 0]];
};

/** The numbers that stand in the same place, less each other. */
const differences = (a, b) => {
  const [one, other] = [new Map(cellsOf(a)), new Map(cellsOf(b))];
  return new Map([...new Set([...one.keys(), ...other.keys()])].map((key) => [key, (one.get(key) ?? 0) - (other.get(key) ?? 0)]));
};

/** How much two figures or lists of rows differ, without a sign. */
function sizeOf(a, b) {
  const signed = apart(a, b);
  if (signed !== null) return Math.abs(signed);
  if (typeof a !== 'object' || typeof b !== 'object' || !a || !b) return LARGEST;
  return [...differences(a, b).values()].reduce((sum, one) => sum + Math.abs(one), 0) || LARGEST / 2;
}

/** The faults that are needed for the same figure as all of them, without any one that can be left out. */
function needed(figureWith, faults) {
  const [none, all] = [figureWith([]), figureWith(faults)];
  const bySize = [...faults].sort((a, b) => sizeOf(figureWith([a]), none) - sizeOf(figureWith([b]), none));
  const without = (ids) => bySize.reduce((kept, id) => {
    const rest = kept.filter((one) => one !== id);
    return isSame(figureWith(rest), all) ? rest : kept;
  }, ids);
  // One that was needed at first can be left out once another one is gone.
  return without(without(bySize));
}

/** The others that would have taken the figure the same way, but are hidden by a larger cause, such as a charge that is not covered on a bill with no discount at all. */
function hidden(figureWith, faults, causes) {
  const [suite, all] = [figureWith([]), figureWith(faults)];
  const difference = apart(all, suite);
  const sameWay = (id) => apart(figureWith([id]), suite) * difference > 0;
  return faults.filter((id) => !causes.includes(id) && !ONLY_CENTAVOS.has(id) && sameWay(id)).reduce((found, id) => {
    const named = [...causes, ...found, id];
    return goTogether(named) && isSame(figureWith(named), all) ? [...found, id] : found;
  }, []);
}

/** The causes of a difference, the largest first. figureWith gives the figure with the faults of a list on. */
export function causesOf(figureWith, faults) {
  const suite = figureWith([]);
  if (isSame(figureWith(faults), suite)) return [];
  const causes = needed(figureWith, faults);
  const named = [...causes, ...hidden(figureWith, faults, causes)];
  const weight = (id) => sizeOf(figureWith([id]), suite) + sizeOf(figureWith(named), figureWith(named.filter((one) => one !== id)));
  return largestFirst(named, weight);
}

const inOrder = (ids) => [...ids].sort((a, b) => ORDER.indexOf(a) - ORDER.indexOf(b));
/** What leaves a figure out comes first, and centavos only when there is nothing else. */
function canLead(ids) {
  const missing = ids.filter((id) => id.endsWith('Missing'));
  if (missing.length > 0) return missing;
  return ids.every((id) => ONLY_CENTAVOS.has(id)) ? ids : ids.filter((id) => !ONLY_CENTAVOS.has(id));
}

function largestFirst(ids, weight) {
  const [first] = canLead(inOrder(ids)).sort((a, b) => weight(b) - weight(a));
  return [first, ...inOrder(ids).filter((id) => id !== first)];
}

/** Whether the difference is another one when no digit is rounded or cut off. */
export function hasRounding(figureWith, ids) {
  const shown = differences(figureWith(ids), figureWith([]));
  const exact = unrounded(() => differences(figureWith(ids), figureWith([])));
  return [...shown].some(([key, value]) => Math.abs(value - (exact.get(key) ?? 0)) > 1e-7);
}

/** Rounding is told as well when a part of the difference comes from it, even a part of a centavo. */
export function withRounding(causes, figureWith, faults) {
  if (causes.some((id) => ONLY_CENTAVOS.has(id) || id === 'vatOfSale') || !hasRounding(figureWith, causes)) return causes;
  const choices = [['rounding'], ['perCharge'], ['taxEach'], ['taxEach', 'halfCentavo']].filter((ids) => ids.every((id) => faults.includes(id))).map((ids) => [...causes, ...ids]);
  // Two ways of rounding can cancel out, and then both are told.
  return choices.find((ids) => isSame(figureWith(ids), figureWith(causes))) ?? choices[0] ?? causes;
}

/** One id for causes that add up. */
export const together = (ids) => ids.join('+');

/** Every id that causes of one field can have together: each set of two or more, with each of its causes as the largest. */
export function setsOfCauses(groups) {
  const found = new Set();
  for (const faults of groups) {
    const sets = inOrder(faults).reduce((all, id) => [...all, ...all.map((ids) => [...ids, id])], [[]]);
    for (const ids of sets.filter((one) => one.length > 1 && goTogether(one))) for (const first of canLead(ids)) found.add(together([first, ...ids.filter((id) => id !== first)]));
  }
  return [...found];
}
