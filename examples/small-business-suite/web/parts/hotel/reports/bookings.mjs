// Bookings as a list: every booking ever made, and what the ones that ended in a range came to.
import { cmp, countOf, dayOf, fail, isBlank, listAll, listSome, orZero, stayOf, stored, sumOf } from '../commands/common.mjs';
import { customerIds } from '../commands/customers.mjs';
import { owedOn } from '../commands/money.mjs';
import { HAS_VALUE, arrivingBookings, foliosOf, reservedBookings } from './many.mjs';
import { aroundDays, byId, fromTill, lineTotals, rangeOf, saysVat, trueAmounts } from './reading.mjs';

const ROWS_SHOWN = 200;
/** Up to so many bookings are read whole. After that the store looks for the ones that are wanted. */
const READ_WHOLE = 2000;

/** Money by where it stands: received (deposits used included), given back, and `paid`, which is what is left of that. Put on account is apart. */
function moneyOf(folio) {
  const amount = (kinds, onCredit) => sumOf(folio.payments.filter((p) => kinds.includes(p.Kind) && (p.MethodKind === 'OnCredit') === onCredit), 'Amount');
  const { balance, depositHeld } = owedOn(folio.lines, folio.payments);
  const [received, refunds] = [amount(['Payment', 'DepositUse'], false), amount(['Refund'], false)];
  return {
    received: stored(received), refunds: stored(refunds), paid: stored(received.sub(refunds)), onCredit: stored(amount(['Payment'], true).sub(amount(['Refund'], true))),
    depositHeld: stored(depositHeld), balance: stored(balance),
  };
}

async function rowsOf(store, bookings) {
  const folios = [...(await foliosOf(store, bookings)).values()];
  const [rooms, agents] = await Promise.all([byId(store, folios.flatMap((f) => f.nights.map((n) => n.Room))), byId(store, folios.map((f) => f.booking.Agent))]);
  return Promise.all(folios.map(async (folio) => {
    const { gross, lessVat, statutoryDiscount, otherDiscount, vat, total } = lineTotals(await trueAmounts(store, folio.lines));
    const stay = stayOf(folio);
    return {
      ...folio.booking, Arrival: stay.arrival, Departure: stay.departure, nights: folio.nights.filter((n) => !n.isDay).length, rooms: [...new Set(folio.nights.map((n) => rooms.get(n.Room)?.Code))],
      agentName: agents.get(folio.booking.Agent)?.Name ?? '', gross, lessVat, statutoryDiscount, otherDiscount, discounts: stored(orZero(statutoryDiscount).add(otherDiscount)), vat, charges: stored(orZero(total).add(fromTill(folio.lines))), ...moneyOf(folio),
    };
  }));
}

const SUMS = ['gross', 'lessVat', 'statutoryDiscount', 'otherDiscount', 'discounts', 'vat', 'charges', 'received', 'paid', 'onCredit', 'refunds', 'depositHeld', 'balance'];
const totalsOf = (rows) => ({ bookings: rows.length, nights: rows.reduce((n, r) => n + r.nights, 0), ...Object.fromEntries(SUMS.map((name) => [name, stored(sumOf(rows, name))])) });

const digits = (text) => String(text ?? '').replace(/\D/g, '');

function matcher(search) {
  const words = String(search ?? '').trim().toLowerCase();
  if (!words) return () => true;
  const number = /^[\d\s+()-]{4,}$/.test(words) ? digits(words) : '';
  return (b) => [b.Number, b.GuestName, b.Phone, b.EventName].some((text) => String(text ?? '').toLowerCase().includes(words)) || (number && digits(b.Phone).includes(number));
}

/** The bookings of one customer, those made for an entry that was merged into it as well. */
async function ofCustomer(store, customer, read) {
  if (isBlank(customer)) return read(null);
  return (await Promise.all((await customerIds(store, customer)).map(read))).flat();
}

/** The bookings that hold what was typed, as the store finds it. It compares phone numbers as they were written, so the last four digits find the rest. */
async function holding(store, where, search) {
  const words = String(search).trim();
  const phone = digits(words).length >= 4 ? digits(words).slice(-4) : words;
  const lists = await Promise.all([['Number', words], ['GuestName', words], ['EventName', words], ['Phone', words], ['Phone', phone]].map(([name, contains]) => listAll(store, 'booking', { where: { ...where, [name]: { contains } } })));
  return [...new Map(lists.flat().map((booking) => [booking.id, booking])).values()];
}

const MARKS = { InHouse: { Staying: true }, CheckedOut: { Staying: false }, Cancelled: { EndReason: HAS_VALUE }, NoShow: { EndReason: HAS_VALUE } };

/** The bookings of all years, when there are too many to read each time: those that hold the words, or are in the state, or else the newest `limit`. `total` says how many there are of these. */
async function ofAllYears(store, where, { search, state, limit }) {
  if (!isBlank(search)) return holding(store, where, search);
  if (state === 'Reserved') return reservedBookings(store, where);
  if (['Cancelled', 'NoShow'].includes(state)) return listAll(store, 'booking', { where: { ...where, ...MARKS[state] } });
  return listSome(store, 'booking', { where: { ...where, ...MARKS[state] }, limit });
}

/**
 * Every booking, past ones included: { search, from, to, state, room, agent, customer, limit }. from and to are about the arrival. `found` says how many there
 * are; the rows are the newest `limit` of them, and `capped` is true when that is not all, which the screen says beside them. A part has no `totals`: they are null.
 */
export async function pastBookings(store, { search, from, to, state, room, agent, customer, limit = ROWS_SHOWN } = {}) {
  if (from && to && to < from) fail('The last day must not be before the first.', 'to');
  const where = isBlank(agent) ? {} : { Agent: agent };
  const isMany = !from && !to && isBlank(customer) && await countOf(store, 'booking', where) > READ_WHOLE;
  if (isMany && room && isBlank(search)) fail('There are too many bookings to look for a room in all of them. Choose the days of arrival as well.', 'from');
  const [all, inRoom] = await Promise.all([
    isMany ? ofAllYears(store, where, { search, state, limit })
      : ofCustomer(store, customer, (Customer) => arrivingBookings(store, { from, to }, { where: { ...where, ...(Customer && { Customer }) }, state: state || undefined })),
    room ? listAll(store, 'roomNight', { where: { Room: room, Hold: 'Guest', ...(from && { Night: { gte: from } }) } }) : null,
  ]);
  const ids = inRoom && new Set(inRoom.map((n) => n.Booking));
  const matches = matcher(search);
  const found = all.filter((b) => (!ids || ids.has(b.id)) && (!state || b.state === state) && matches(b)).sort((a, b) => cmp(b.Arrival, a.Arrival) || cmp(b.Number ?? '', a.Number ?? ''));
  const rows = await rowsOf(store, found.slice(0, limit));
  const count = all.capped ? all.total : found.length;
  const capped = count > rows.length;
  return { rows, totals: capped ? null : totalsOf(rows), found: count, capped };
}

/** Bookings by the day the guest left, each once whatever was paid and however often: { from, to }. */
export async function salesByBooking(store, options) {
  const range = rangeOf(options);
  const ended = await listAll(store, 'booking', { where: { ActualOut: aroundDays(range) }, state: 'CheckedOut' });
  const wanted = ended.filter((b) => dayOf(b.ActualOut) >= range.from && dayOf(b.ActualOut) <= range.to);
  const rows = (await rowsOf(store, wanted)).map((row) => ({ ...row, checkedOut: dayOf(row.ActualOut) })).sort((a, b) => cmp(a.checkedOut, b.checkedOut) || cmp(a.Number ?? '', b.Number ?? ''));
  const totals = totalsOf(rows);
  const hadVat = [totals.vat, totals.lessVat].some((amount) => amount !== 0);
  return { ...range, rows, totals, saysVat: hadVat || await saysVat(store, range) };
}
