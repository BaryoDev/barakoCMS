// The guest ledger: what every bill comes to at the end of a day.
import { CODES } from '../../books/chart.mjs';
import { balancesAt, net } from '../../books/ledger.mjs';
import { addDays, cmp, dayFrom, daysBetween, dec, listAll, stored, sumOf, today } from '../commands/common.mjs';
import { openBills } from '../commands/bill-sums.mjs';
import { bookingOn, stoodOn } from '../commands/history.mjs';
import { owedOn } from '../commands/money.mjs';
import { leftToPost, postedOn } from '../commands/posting.mjs';
import { byId } from './reading.mjs';

const BUCKETS = [[0, 'Staying or not yet due'], [30, '1 to 30 days'], [60, '31 to 60 days'], [90, '61 to 90 days'], [Infinity, 'Over 90 days']];

/** Everything written on one bill, each entry as it is now. */
const writtenOn = (store, booking) => Promise.all(['folioLine', 'payment'].map((type) => listAll(store, type, { where: { Booking: booking } })));

async function rowOf(store, booking, date) {
  const [lines, payments] = await writtenOn(store, booking.id);
  const upTo = (rows) => rows.filter((row) => row.state === 'Posted' && row.BusinessDate <= date);
  const owed = owedOn(upTo(lines), upTo(payments));
  const last = lines.filter((line) => stoodOn(line, date)).map((line) => line.Night).filter(Boolean).sort().at(-1);
  const departure = last ? addDays(last, 1) : booking.Departure;
  const age = departure < date ? daysBetween(departure, date) : 0;
  return {
    booking: booking.id, number: booking.Number, guest: booking.GuestName, state: bookingOn(booking, date).state, departure, age, bucket: BUCKETS.find(([most]) => age <= most)[1],
    charges: stored(owed.charges), paid: stored(owed.paid), depositHeld: stored(owed.depositHeld), balance: stored(owed.balance),
  };
}

/**
 * What every bill comes to at the end of a day: charges dated up to it less money taken up to it. `books` is what the books say about the same total,
 * see inTheBooks.
 */
export async function guestLedger(store, { date: asked } = {}, ctx) {
  const date = dayFrom(asked ?? (ctx && today(ctx)), 'date', 'report');
  const open = [...await openBills(store, date)].filter(([, { balance, deposit }]) => !balance.isZero() || !deposit.isZero()).map(([id]) => id);
  const bookings = await byId(store, open);
  const rows = (await Promise.all(open.map((id) => rowOf(store, bookings.get(id), date))))
    .filter((row) => row.balance !== 0 || row.depositHeld !== 0).sort((a, b) => b.age - a.age || cmp(a.guest, b.guest) || cmp(a.number ?? '', b.number ?? ''));
  const ages = BUCKETS.map(([, bucket]) => ({ bucket, balance: stored(sumOf(rows.filter((r) => r.bucket === bucket), 'balance')) }));
  const totals = { balance: stored(sumOf(rows, 'balance')), depositHeld: stored(sumOf(rows, 'depositHeld')) };
  return { date, rows, ages, totals, books: await inTheBooks(store, date, totals.balance) };
}

/**
 * The guest ledger account at the end of the day, worked out from the journals and so on another way than the bills: { posted: false } when this day is
 * not in the books or not all of it, { posted: true, balance, difference } when it is, and null for somebody who may not read the books.
 */
async function inTheBooks(store, date, total) {
  if (!store.definition('journal') || !['journal', 'account', 'shift'].every((type) => store.can('read', type))) return null;
  if ((await postedOn(store, date)).length === 0 || (await leftToPost(store, date)).lines.length > 0) return { posted: false };
  const balance = net((await balancesAt(store, date)).get(CODES.guestLedger));
  return { posted: true, balance: stored(balance), difference: stored(dec(total).sub(balance)) };
}
