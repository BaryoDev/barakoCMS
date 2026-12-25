// Reports over a range of days, both ends included.
import { addDays, cmp, dayFrom, daysBetween, dec, listAll, orZero, stored, sumOf, today } from '../commands/common.mjs';
import { bookingOn, stoodOn } from '../commands/history.mjs';
import { isReversal } from '../commands/lines.mjs';
import { owedOn } from '../commands/money.mjs';
import { arrivingBookings, postedLines } from './many.mjs';
import { approversOf, between, byId, EXTRAS, extrasMoney, fromTill, groupBy, guestRooms, kindRows, lineTotals, rangeOf, roomMoney, saysVat, share, trueAmounts } from './reading.mjs';

const REPORT_LIMIT = 20000;

const linesIn = (store, range, state = 'Posted') => between(store, 'folioLine', 'BusinessDate', range, state);

const NO_ROOM = 'Not one room';

/** A late check-out names no room. It is for the room the guest slept in last, unless there were several. */
async function withRooms(store, lines) {
  const open = [...new Set(lines.filter((l) => !l.Room).map((l) => l.Booking))];
  const nights = new Map(await Promise.all(open.map(async (id) => [id, await listAll(store, 'roomNight', { where: { Booking: id }, state: 'Held' })])));
  return lines.map((line) => {
    if (line.Room) return line;
    const before = nights.get(line.Booking).filter((n) => n.Night <= line.BusinessDate);
    const last = before.map((n) => n.Night).sort().at(-1);
    const rooms = new Set(before.filter((n) => n.Night === last).map((n) => n.Room));
    return rooms.size === 1 ? { ...line, Room: [...rooms][0] } : line;
  });
}

/**
 * What the rooms earn by the night each charge is for. Days to come are in it as they are booked now, and `toCome` says how much that is.
 * Function rooms are sold by the day and stand beside it, in `functions`: they are in no other figure here.
 */
export async function roomRevenue(store, options, ctx) {
  const range = rangeOf(options);
  const now = ctx ? today(ctx) : null;
  const [found, { all, guest }] = await Promise.all([linesIn(store, range), guestRooms(store)]);
  const lines = await withRooms(store, found.filter((l) => l.Kind === 'Room' || EXTRAS.includes(l.Kind)));
  const groups = groupBy(lines, 'Room');
  const shown = all.filter((room) => groups.has(room.id) || guest.includes(room));
  const byRoom = shown.map((room) => ({ id: room.id, room: room.Code, type: room.type?.Name ?? '', ...figures(groups.get(room.id) ?? [], range.days) }));
  const byType = [...groupBy(shown, (r) => r.type?.Name ?? '')].map(([type, rooms]) => ({ type, rooms: rooms.length, ...figures(rooms.flatMap((r) => groups.get(r.id) ?? []), range.days * rooms.length) }));
  const nowhere = lines.filter((l) => !l.Room);
  if (nowhere.length > 0) {
    byRoom.push({ id: 'none', room: NO_ROOM, type: '', ...figures(nowhere, 0) });
    byType.push({ type: NO_ROOM, rooms: 0, ...figures(nowhere, 0) });
  }
  const later = roomMoney(now ? lines.filter((l) => l.BusinessDate > now) : []);
  const halls = found.filter((l) => l.Kind === 'Function');
  const functions = { days: sumOf(halls, 'Qty').toNumber(), revenue: roomMoney(halls.map((l) => ({ ...l, Kind: 'Room' }))).revenue };
  return { ...range, ...figures(lines, range.days * guest.length), toCome: { nights: later.nightsSold, revenue: later.revenue }, functions, byRoom, byType, saysVat: await saysVat(store, range, lines), capped: found.capped };
}

const figures = (lines, nightsToSell) => {
  const money = roomMoney(lines);
  return { ...money, extras: extrasMoney(lines), occupancy: share(money.nightsSold, nightsToSell) };
};

export async function salesByKind(store, options) {
  const range = rangeOf(options);
  const found = await linesIn(store, range);
  const lines = await trueAmounts(store, found);
  return { ...range, rows: kindRows(lines), totals: lineTotals(lines), fromTill: fromTill(lines), saysVat: await saysVat(store, range, lines), capped: found.capped };
}

export async function discountRegister(store, options) {
  const range = rangeOf(options);
  const found = await linesIn(store, range);
  const lines = (await trueAmounts(store, found)).filter((l) => (l.DiscountKind ?? 'None') !== 'None');
  const approvers = await approversOf(store, lines, (line, old) => line.DiscountKind === old.DiscountKind);
  const named = await byId(store, lines.flatMap((l) => [l.Booking, approvers.get(l.id)]));
  const rows = lines.sort((a, b) => cmp(a.Seq ?? 0, b.Seq ?? 0)).map((l) => ({
    id: l.id, date: l.BusinessDate, night: l.Night ?? null, ...bookingFacts(named, l), description: l.Description,
    kind: l.DiscountKind, ids: l.DiscountIds ?? '', names: l.DiscountNames ?? '', approvedBy: named.get(approvers.get(l.id))?.Name ?? '', people: l.People ?? null, entitled: l.Entitled ?? null,
    gross: stored(l.Gross), lessVat: stored(orZero(l.LessVat)), discount: stored(orZero(l.StatutoryDiscount).add(orZero(l.OtherDiscount))), total: stored(l.LineTotal),
  })).sort(byDateAndBooking);
  const totals = [...groupBy(rows, 'kind')].map(([kind, of]) => ({ kind, count: of.length, ...Object.fromEntries(['gross', 'lessVat', 'discount', 'total'].map((name) => [name, stored(sumOf(of, name))])) }));
  return { ...range, rows, totals, saysVat: await saysVat(store, range, lines), capped: found.capped };
}

const byDateAndBooking = (a, b) => cmp(a.date, b.date) || cmp(a.number, b.number);
const bookingFacts = (bookings, row) => ({ booking: row.Booking ?? null, number: bookings.get(row.Booking)?.Number ?? '', guest: bookings.get(row.Booking)?.GuestName ?? '' });

/** Voided charges and payments, and charges of a finished day that were taken back later. */
export async function voidRegister(store, options) {
  const range = rangeOf(options);
  const [voided, posted, payments] = await Promise.all([linesIn(store, range, 'Voided'), linesIn(store, range), between(store, 'payment', 'BusinessDate', range, 'Voided')]);
  const back = posted.filter(isReversal);
  const bookings = await byId(store, [...voided, ...back, ...payments].map((row) => row.Booking));
  const row = (what, how, entry, amount, description, reason) => ({ id: entry.id, date: entry.BusinessDate, what, how, ...bookingFacts(bookings, entry), description, amount: stored(amount), reason });
  const rows = [
    ...voided.map((l) => row('Charge', 'Voided', l, l.LineTotal, l.Description, l.VoidReason)),
    ...back.map((l) => row('Charge', 'Taken back', l, dec(l.LineTotal).neg(), l.Description, '')),
    ...payments.map((p) => row('Payment', 'Voided', p, p.Amount, `${p.Kind} ${p.Number ?? ''}`.trim(), p.VoidReason)),
  ].sort(byDateAndBooking);
  return { ...range, rows, totals: { count: rows.length, amount: stored(sumOf(rows, 'amount')) }, capped: voided.capped || posted.capped || payments.capped };
}

async function arrivingIn(store, range) {
  const bookings = await arrivingBookings(store, range);
  const lines = await postedLines(store, bookings);
  const rows = bookings.map((booking) => ({ booking, charges: sumOf(lines.get(booking.id), 'LineTotal'), nights: sumOf(lines.get(booking.id).filter((l) => l.Kind === 'Room'), 'Qty').toNumber() }));
  rows.capped = bookings.capped;
  return rows;
}

/** Worked out from the bill as it stands now, for guests who came in the range. */
export async function agentCommission(store, options) {
  const range = rangeOf(options);
  const found = await arrivingIn(store, range);
  const came = found.filter(({ booking }) => booking.Agent && ['InHouse', 'CheckedOut'].includes(booking.state));
  const agents = await byId(store, came.map(({ booking }) => booking.Agent));
  const rows = came.map(({ booking, charges, nights }) => ({
    booking: booking.id, number: booking.Number, guest: booking.GuestName, agent: booking.Agent, agentName: agents.get(booking.Agent)?.Name ?? '', arrival: booking.Arrival, nights, charges: stored(charges),
    percent: booking.AgentPercent ?? 0, amount: booking.AgentAmount ?? 0, commission: stored(charges.mul(orZero(booking.AgentPercent)).div(100).add(orZero(booking.AgentAmount))),
  }));
  const totals = [...groupBy(rows, 'agent')].map(([agent, of]) => ({ agent, agentName: of[0].agentName, bookings: of.length, charges: stored(sumOf(of, 'charges')), commission: stored(sumOf(of, 'commission')) }));
  return { ...range, rows, totals, total: stored(sumOf(rows, 'commission')), capped: found.capped };
}

export async function bookingsBySource(store, options) {
  const range = rangeOf(options);
  const found = await arrivingIn(store, range);
  const rows = [...groupBy(found, ({ booking }) => booking.Source ?? 'Other')].map(([source, of]) => {
    const kept = of.filter(({ booking }) => !['Cancelled', 'NoShow'].includes(booking.state));
    const inState = (state) => of.filter(({ booking }) => booking.state === state).length;
    return { source, bookings: kept.length, nights: kept.reduce((n, r) => n + r.nights, 0), charges: stored(sumOf(kept, 'charges')), cancelled: inState('Cancelled'), noShow: inState('NoShow') };
  }).sort((a, b) => b.bookings - a.bookings || cmp(a.source, b.source));
  return { ...range, rows, totals: { bookings: rows.reduce((n, r) => n + r.bookings, 0), nights: rows.reduce((n, r) => n + r.nights, 0), charges: stored(sumOf(rows, 'charges')) }, capped: found.capped };
}

const BUCKETS = [[0, 'Staying or not yet due'], [30, '1 to 30 days'], [60, '31 to 60 days'], [90, '61 to 90 days'], [Infinity, 'Over 90 days']];

/** What every bill comes to at the end of a day: charges dated up to it less money taken up to it. Its total is the guest ledger in the books. */
export async function guestLedger(store, { date: asked } = {}, ctx) {
  const date = dayFrom(asked ?? (ctx && today(ctx)), 'date', 'report');
  const query = { state: 'Posted', limit: REPORT_LIMIT };
  const [everything, payments, bookings] = await Promise.all([listAll(store, 'folioLine', { limit: REPORT_LIMIT }), listAll(store, 'payment', query), listAll(store, 'booking', { limit: REPORT_LIMIT })]);
  const lines = everything.filter((line) => line.state === 'Posted');
  const upTo = (rows) => groupBy(rows.filter((row) => row.BusinessDate <= date), 'Booking');
  const [charged, paid, everyLine] = [upTo(lines), upTo(payments), groupBy(everything.filter((line) => stoodOn(line, date)), 'Booking')];
  const rows = bookings.map((booking) => {
    const owed = owedOn(charged.get(booking.id) ?? [], paid.get(booking.id) ?? []);
    const last = (everyLine.get(booking.id) ?? []).map((l) => l.Night).filter(Boolean).sort().at(-1);
    const departure = last ? addDays(last, 1) : booking.Departure;
    const age = departure < date ? daysBetween(departure, date) : 0;
    return {
      booking: booking.id, number: booking.Number, guest: booking.GuestName, state: bookingOn(booking, date).state, departure, age, bucket: BUCKETS.find(([most]) => age <= most)[1],
      charges: stored(owed.charges), paid: stored(owed.paid), depositHeld: stored(owed.depositHeld), balance: stored(owed.balance),
    };
  }).filter((row) => row.balance !== 0 || row.depositHeld !== 0).sort((a, b) => b.age - a.age || cmp(a.guest, b.guest));
  const ages = BUCKETS.map(([, bucket]) => ({ bucket, balance: stored(sumOf(rows.filter((r) => r.bucket === bucket), 'balance')) }));
  return { date, rows, ages, totals: { balance: stored(sumOf(rows, 'balance')), depositHeld: stored(sumOf(rows, 'depositHeld')) }, capped: Boolean(everything.capped || payments.capped || bookings.capped) };
}
