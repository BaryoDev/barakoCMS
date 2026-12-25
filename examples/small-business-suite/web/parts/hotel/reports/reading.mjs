// How the reports read the store: ranges of days, and names looked up once.
import { LIST_LIMIT, addDays, dayFrom, daysBetween, dec, fail, flat, groupBy, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { isReversal, mirrorId } from '../commands/lines.mjs';

export { groupBy } from '../commands/common.mjs';

export function rangeOf({ from, to }) {
  dayFrom(from, 'from', 'first');
  dayFrom(to, 'to', 'last');
  if (to < from) fail('The last day must not be before the first.', 'to');
  return { from, to, days: daysBetween(from, to) + 1 };
}

/** Entries whose day field falls in the range, both ends included. */
export const between = (store, type, field, { from, to }, state) => listAll(store, type, { where: { [field]: { gte: from, lte: to } }, state, limit: LIST_LIMIT * 10 });

/** Moments are kept in world time, so a range of local days asks for a day more on both sides and the days are then compared exactly. */
export const aroundDays = ({ from, to }) => ({ gte: addDays(from, -1), lte: addDays(to, 2) });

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

/** A sale of the till on the bill of a guest is counted at the till, with its VAT, and not once more as a sale of the hotel. */
export const ofHotel = (lines) => lines.filter((line) => !line.Sale);
export const fromTill = (lines) => stored(sumOf(lines.filter((line) => line.Sale), 'LineTotal'));

/** A business that is not registered for VAT writes its charges with a rate of zero. */
const hasRate = (line) => !orZero(line.VatRate).isZero();

/** Whether a report has to say anything about VAT: the business was registered on one of the days, or a charge has a rate. */
export async function saysVat(store, { from, to }, lines = []) {
  if (lines.some(hasRate)) return true;
  return (await listAll(store, 'taxSetting')).some((t) => t.VatRegistered && t.EffectiveFrom <= to && !(t.ReplacedOn && t.ReplacedOn <= from));
}

export const lineTotals = (lines) => totalsOf(ofHotel(lines));
const totalsOf = (lines) => ({
  gross: stored(sumOf(lines, 'Gross')), lessVat: stored(sumOf(lines, 'LessVat')), statutoryDiscount: stored(sumOf(lines, 'StatutoryDiscount')),
  otherDiscount: stored(sumOf(lines, 'OtherDiscount')), vatable: stored(sumOf(lines.filter(hasRate), 'VatableSales')), vat: stored(sumOf(lines, 'VatAmount')),
  exempt: stored(sumOf(lines, 'ExemptSales')), outsideVat: stored(sumOf(lines.filter((line) => !hasRate(line)), 'VatableSales')), serviceCharge: stored(sumOf(lines, 'ServiceCharge')), total: stored(sumOf(lines, 'LineTotal')),
});

/** Entries by id, each read once. */
export async function byId(store, ids) {
  const wanted = [...new Set(ids.filter(Boolean))];
  const found = await Promise.all(wanted.map((id) => store.get(id)));
  return new Map(found.filter(Boolean).map((entry) => [entry.id, flat(entry)]));
}

/**
 * Who approved each charge: Map id -> staff id. A charge that took the place of an approved one keeps that approval without asking again, so the name
 * is on the first of them. isKept(line, old) says whether what was approved is still the same thing.
 */
export async function approversOf(store, lines, isKept = () => true) {
  const found = new Map(lines.filter((line) => line.ApprovedBy).map((line) => [line.id, line.ApprovedBy]));
  let open = lines.filter((line) => !line.ApprovedBy && line.Replaces).map((line) => ({ id: line.id, last: line }));
  for (let hops = 0; open.length > 0 && hops < 50; hops += 1) {
    const before = await byId(store, open.map(({ last }) => last.Replaces));
    open = open.map(({ id, last }) => ({ id, last: before.get(last.Replaces), from: last })).filter(({ last, from }) => last && isKept(from, last));
    open.filter(({ last }) => last.ApprovedBy).forEach(({ id, last }) => found.set(id, last.ApprovedBy));
    open = open.filter(({ last }) => !last.ApprovedBy && last.Replaces);
  }
  return found;
}

const LINE_KINDS = ['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Function', 'Package', 'Restaurant', 'Other', 'Deduction'];

export function kindRows(lines) {
  const groups = groupBy(ofHotel(lines), 'Kind');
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

const withVat = (lines) => ['VatableSales', 'ExemptSales', 'VatAmount'].reduce((all, field) => all.add(sumOf(lines, field)), dec(0));

/** Extra beds, extra breakfasts and late check-outs, counted as the rooms are. */
export const EXTRAS = ['ExtraBed', 'ExtraBreakfast', 'LateCheckOut'];
export const extrasMoney = (lines) => stored(withVat(lines.filter((line) => EXTRAS.includes(line.Kind))));

/** Room charges with VAT and after discounts, without the service charge, which belongs to the staff. */
export const roomMoney = (lines) => {
  const rooms = lines.filter((l) => l.Kind === 'Room');
  const net = sumOf(rooms, 'VatableSales').add(sumOf(rooms, 'ExemptSales'));
  const nightsSold = sumOf(rooms, 'Qty').toNumber();
  const revenue = net.add(sumOf(rooms, 'VatAmount'));
  return { nightsSold, revenue: stored(revenue), netRevenue: stored(net), averageRate: average(revenue, nightsSold) };
};
