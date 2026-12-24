// How the reports read the store: a day at a time for short ranges, and names looked up once.
import { LIST_LIMIT, dayFrom, daysBetween, dec, eachDay, fail, flat, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { isReversal, mirrorId } from '../commands/lines.mjs';

const DAYS_ONE_BY_ONE = 62;

export function rangeOf({ from, to }) {
  dayFrom(from, 'from', 'first');
  dayFrom(to, 'to', 'last');
  if (to < from) fail('The last day must not be before the first.', 'to');
  return { from, to, days: daysBetween(from, to) + 1 };
}

/** Entries whose day field falls in the range, both ends included. */
export async function between(store, type, field, { from, to, days }, state) {
  if (days > DAYS_ONE_BY_ONE) {
    const all = await listAll(store, type, { state, limit: LIST_LIMIT * 4 });
    const rows = all.filter((row) => row[field] >= from && row[field] <= to);
    rows.capped = all.capped;
    return rows;
  }
  const found = await Promise.all(eachDay(from, to).map((day) => listAll(store, type, { where: { [field]: day }, state })));
  const rows = found.flat();
  rows.capped = found.some((list) => list.capped);
  return rows;
}

/**
 * A line that takes back a charge with a promo carries only the price after the promo. For a register it has to show the
 * same gross and discount as that charge, with the sign turned.
 */
export async function trueAmounts(store, lines) {
  const known = new Map(lines.map((line) => [line.id, line]));
  return Promise.all(lines.map(async (line) => {
    if (!isReversal(line) || ['None', 'Senior', 'PWD', 'Athlete', 'SoloParent'].includes(line.DiscountKind ?? 'None')) return line;
    const first = known.get(mirrorId(line.id)) ?? flat(await store.get(mirrorId(line.id)));
    return { ...line, Gross: stored(dec(first.Gross).neg()), OtherDiscount: stored(orZero(first.OtherDiscount).neg()) };
  }));
}

export const lineTotals = (lines) => ({
  gross: stored(sumOf(lines, 'Gross')), lessVat: stored(sumOf(lines, 'LessVat')), statutoryDiscount: stored(sumOf(lines, 'StatutoryDiscount')),
  otherDiscount: stored(sumOf(lines, 'OtherDiscount')), vatable: stored(sumOf(lines, 'VatableSales')), vat: stored(sumOf(lines, 'VatAmount')),
  exempt: stored(sumOf(lines, 'ExemptSales')), serviceCharge: stored(sumOf(lines, 'ServiceCharge')), total: stored(sumOf(lines, 'LineTotal')),
});

export function groupBy(rows, keyOf) {
  const groups = new Map();
  for (const row of rows) {
    const key = typeof keyOf === 'function' ? keyOf(row) : row[keyOf];
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(row);
  }
  return groups;
}

/** Entries by id, each read once. */
export async function byId(store, ids) {
  const wanted = [...new Set(ids.filter(Boolean))];
  const found = await Promise.all(wanted.map((id) => store.get(id)));
  return new Map(found.filter(Boolean).map((entry) => [entry.id, flat(entry)]));
}

const LINE_KINDS = ['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Function', 'Package', 'Restaurant', 'Other', 'Deduction'];

export function kindRows(lines) {
  const groups = groupBy(lines, 'Kind');
  return LINE_KINDS.filter((kind) => groups.has(kind)).map((kind) => ({ kind, count: groups.get(kind).length, qty: sumOf(groups.get(kind), 'Qty').toNumber(), ...lineTotals(groups.get(kind)) }));
}

/** Rooms that are sold by the night to guests, with their type. */
export async function guestRooms(store) {
  const [rooms, types] = await Promise.all([listAll(store, 'room'), listAll(store, 'roomType')]);
  const typed = new Map(types.map((t) => [t.id, t]));
  const all = rooms.map((room) => ({ ...room, type: typed.get(room.RoomType) }))
    .sort((a, b) => (a.Sort ?? 9999) - (b.Sort ?? 9999) || String(a.Code).localeCompare(String(b.Code), 'en', { numeric: true }));
  return { all, guest: all.filter((r) => !r.Inactive && r.type?.Use !== 'Function') };
}

export const share = (part, whole) => (whole > 0 ? dec(part).div(whole).round(4).toNumber() : 0);
export const average = (total, count) => (dec(count).cmp(0) > 0 ? stored(dec(total).div(count)) : 0);

/** Room charges with VAT and after discounts, without the service charge, which belongs to the staff. */
export const roomMoney = (lines) => {
  const rooms = lines.filter((l) => l.Kind === 'Room');
  const net = sumOf(rooms, 'VatableSales').add(sumOf(rooms, 'ExemptSales'));
  const nightsSold = sumOf(rooms, 'Qty').toNumber();
  const revenue = net.add(sumOf(rooms, 'VatAmount'));
  return { nightsSold, revenue: stored(revenue), netRevenue: stored(net), averageRate: average(revenue, nightsSold) };
};
