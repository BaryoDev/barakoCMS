// A ticket: what is on it, what is taken off, and what it comes to by the shop's own arithmetic.
import { mondayOf, partOf, pesos, sum, units } from './numbers.mjs';
import { BY_LAW, priced } from './record.mjs';

const WEEKLY = 250000;
const REASON = 'Agreed with the supervisor';

/** Goods a customer brings to the till. With `plain` nothing is taken off, for goods that are kept for later. */
export function fillTicket(shop, count, { plain = false, tracked = false } = {}) {
  const { chance, record } = shop;
  const goods = shop.goods ??= [...record.items.values()].filter((item) => !item.isPack || chance.is(0.8));
  const lines = [];
  for (let i = 0; i < count; i++) {
    const item = record.items.get(chance.one(goods).id);
    if (tracked && !item.tracked) continue;
    const unit = item.units.length > 0 && chance.is(0.12) ? item.units[0] : null;
    if (lines.some((line) => line.item === item.id) && !chance.is(0.05)) continue;
    const qty = unit || item.isPack ? 1000 : item.isKilo ? weighed(chance) : chance.weighted([[1, 40], [2, 22], [3, 12], [4, 7], [6, 6], [10, 4], [12, 3]]) * 1000;
    const list = unit ? unit.price : item.price;
    lines.push({ item: item.id, unit: unit?.id, unitName: unit?.name ?? item.unit, factor: unit?.factor ?? 1, qty, list, price: list, ...(plain ? {} : lessOnLine(chance, list)) });
  }
  return lines;
}

const weighed = (chance) => (chance.is(0.5) ? chance.from(1, 12) * 250 : chance.from(80, 4200));

function lessOnLine(chance, list) {
  const roll = chance.next();
  if (roll < 0.02) return { price: list - partOf(list, chance.from(1, 15), 100), reason: REASON };
  if (roll < 0.045) return { percent: chance.one([200, 500, 750, 1000]) };
  if (roll < 0.06) return { off: Math.max(1, partOf(list, chance.from(1, 20), 100)) };
  return {};
}

export function discountFor(shop, lines) {
  const { chance } = shop;
  if (chance.is(0.08)) {
    const card = chance.one(shop.cards);
    return { kind: chance.is(0.06) ? 'Athlete' : card.kind, id: card.id, name: card.name };
  }
  if (lines.some((line) => line.percent || line.off)) return null;
  if (chance.is(0.03)) return { kind: 'Promo', percent: chance.one([300, 500, 1000, 1250]), reason: REASON };
  if (chance.is(0.02)) return { kind: 'Manual', off: Math.max(1, partOf(sum(lines, (line) => partOf(line.qty, line.price, 1000)), chance.from(1, 12), 100)), reason: REASON };
  return null;
}

/** Gives { lines, total, cut, use }: each line with its amounts, what is taken off without the law asking for it, and the basic goods that count for the week. */
export function priceTicket(shop, lines, discount, day) {
  const { record } = shop;
  const tax = record.tax(day);
  const made = lines.map((line) => {
    const vatRate = record.items.get(line.item).vat === 'Vatable' ? tax.vat : 0;
    return { ...line, back: 0, vatRate, discountKind: line.percent || line.off ? 'Promo' : 'None', amounts: priced({ ...line, vatRate }) };
  });
  const use = !discount ? null : BY_LAW.has(discount.kind) ? byLaw(shop, made, discount, tax, day) : offWhole(made, discount);
  const cut = sum(made.filter((line) => !BY_LAW.has(line.discountKind)), (line) => partOf(line.qty, line.list, 1000) - line.amounts.gross + line.amounts.discount);
  return { lines: made, total: sum(made, (line) => line.amounts.total), cut, use };
}

/** An amount off the whole ticket is spread over the lines by what they cost, so that the parts add up to it. */
function offWhole(made, { kind, percent = 0, off = 0 }) {
  const whole = sum(made, (line) => line.amounts.gross);
  let [seen, given] = [0, 0];
  for (const line of made) {
    seen += line.amounts.gross;
    const upTo = whole === 0 ? 0 : partOf(off, seen, whole);
    Object.assign(line, { discountKind: kind, percent, off: upTo - given, amounts: priced({ ...line, percent, off: upTo - given }) });
    given = upTo;
  }
  return null;
}

function byLaw(shop, made, { kind, id }, tax, day) {
  const week = mondayOf(day);
  let left = Math.max(0, WEEKLY - (shop.record.weekly.get(`${id}|${week}`) ?? 0));
  let covered = 0;
  for (const line of made) {
    const item = shop.record.items.get(line.item);
    const own = { price: line.list, percent: 0, off: 0, reason: undefined, discountKind: kind, discountId: id };
    if (item.isMedicine) {
      const isTaxFree = kind !== 'Athlete' && line.vatRate > 0;
      const amounts = priced({ ...line, price: line.list, law: 'Full', lawRate: tax.law, isTaxFree });
      if (amounts.total <= line.amounts.total) Object.assign(line, own, { amounts, isTaxFree });
    } else if (item.isBasic && kind !== 'Athlete' && left > 0) {
      const part = Math.min(partOf(line.qty, line.list, 1000), left);
      const off = partOf(part, 5, 100);
      const amounts = priced({ ...line, price: line.list, percent: 0, off });
      if (amounts.total > line.amounts.total) continue;
      Object.assign(line, own, { amounts, covered: part, off });
      left -= part;
      covered += part;
    }
  }
  return covered > 0 ? { id, week, amount: covered } : null;
}

export const lineInput = (line) => ({
  item: line.item, unit: line.unit, qty: units(line.qty), ...(line.price !== line.list && { price: pesos(line.price), priceReason: line.reason }), ...(line.percent && { percentOff: line.percent / 100 }), ...(line.off && { amountOff: pesos(line.off) }),
});

export function discountInput(discount) {
  if (!discount) return undefined;
  const { percent, off, ...rest } = discount;
  return { ...rest, ...(percent && { percentOff: percent / 100 }), ...(off && { amountOff: pesos(off) }) };
}

/** Which goods there are not enough of, line after line, and which would be taken from those put aside for somebody. */
export function shortOf(shop, lines, place, except) {
  const { record } = shop;
  const [left, wanted] = [new Map(), new Map()];
  let short = 0;
  for (const line of lines.filter(({ item }) => record.items.get(item).tracked)) {
    const qty = line.qty * line.factor;
    const now = (left.get(line.item) ?? record.onHand(line.item, place)) - qty;
    if (now < 0) short++;
    left.set(line.item, now);
    wanted.set(line.item, (wanted.get(line.item) ?? 0) + qty);
  }
  const held = record.putAside(place, except);
  const aside = [...wanted].filter(([item, qty]) => held.get(item) && record.onHand(item, place) >= qty && record.onHand(item, place) - qty < held.get(item)).length;
  return { short, aside };
}
