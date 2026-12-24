// The daily cash report. Every payment of the day's shifts is counted once, by shift and never by clock.
import { cmp, dayFrom, dec, fail, getOne, listAll, stored, sumOf, today } from '../commands/common.mjs';
import { heldOn } from '../commands/rooms.mjs';
import { drawerFigures, moneyFigures } from '../../shared/drawer.mjs';
import { withNames } from './shift.mjs';
import { arrivals, departures, inHouse } from './stays.mjs';
import { byId, guestRooms, kindRows, lineTotals, roomMoney, share, trueAmounts } from './reading.mjs';

export async function dayReport(store, { date: asked, shift: only } = {}, ctx) {
  const chosen = only ? await getOne(store, 'shift', only, 'Choose a shift.', 'shift') : null;
  const date = dayFrom(asked ?? chosen?.BusinessDate ?? (ctx && today(ctx)), 'date', 'report');
  if (chosen && chosen.BusinessDate !== date) fail('This shift belongs to another day.', 'shift');
  const where = { BusinessDate: date };
  const [shifts, posted, coming, going, inside, rooms] = await Promise.all([
    chosen ? [chosen] : listAll(store, 'shift', { where }), listAll(store, 'folioLine', { where, state: 'Posted' }),
    arrivals(store, { date }), departures(store, { date }), inHouse(store, { date }), roomsOn(store, date),
  ]);
  const money = await moneyOf(store, shifts);
  const lines = await trueAmounts(store, posted);
  const { nightsSold, revenue, averageRate } = roomMoney(lines);
  const { gross, otherDiscount, ...vat } = lineTotals(lines);
  return {
    date, shift: chosen?.id ?? null, ...money, chargesByKind: kindRows(lines), vat, rooms: { ...rooms, nightsSold, revenue, averageRate },
    arrivals: coming.rows, departures: going.rows, inHouse: inside.rows, capped: Boolean(money.capped || posted.capped || coming.capped || going.capped || inside.capped),
  };
}

async function moneyOf(store, shifts) {
  const ordered = [...shifts].sort((a, b) => cmp(a.OpenedAt, b.OpenedAt));
  const [figures, cashiers] = await Promise.all([Promise.all(ordered.map((shift) => drawerFigures(store, shift))), byId(store, ordered.map((s) => s.Cashier))]);
  const payments = figures.flatMap((f) => f.payments);
  const allClosed = ordered.length > 0 && ordered.every((s) => s.state === 'Closed');
  const total = moneyFigures(payments, sumOf(ordered, 'OpeningCash'), figures.flatMap((f) => f.takenOut));
  const countedCash = allClosed ? stored(sumOf(ordered, 'CountedCash')) : null;
  return {
    shifts: ordered.map((shift, i) => {
      const counted = shift.state === 'Closed' ? shift.CountedCash : null;
      return {
        id: shift.id, number: shift.Number, drawer: shift.Drawer, cashier: cashiers.get(shift.Cashier)?.Name ?? '', state: shift.state, openingCash: shift.OpeningCash,
        expectedCash: figures[i].expectedCash, countedCash: counted, overShort: counted === null ? null : stored(dec(counted).sub(figures[i].expectedCash)),
      };
    }),
    ...total, countedCash, overShort: countedCash === null ? null : stored(dec(countedCash).sub(total.expectedCash)),
    payments: await withNames(store, payments), capped: figures.some((f) => f.capped),
  };
}

/** Occupied counts rooms whose guest did arrive, so a no show never makes a finished day look fuller. */
async function roomsOn(store, date) {
  const [{ guest }, held] = await Promise.all([guestRooms(store), heldOn(store, [date])]);
  const ids = new Set(guest.map((r) => r.id));
  const bookings = await byId(store, held.map((n) => n.Booking));
  const occupied = held.filter((n) => n.Hold === 'Guest' && ids.has(n.Room) && bookings.get(n.Booking)?.ActualIn).length;
  return { total: guest.length, blocked: held.filter((n) => n.Hold === 'Maintenance' && ids.has(n.Room)).length, occupied, occupancy: share(occupied, guest.length) };
}
