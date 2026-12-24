// The daily cash report. Every payment of the day's shifts is counted once, by shift and never by clock.
import { cmp, dayFrom, dec, fail, getOne, listAll, stored, sumOf, today } from '../commands/common.mjs';
import { drawerFigures, moneyFigures } from '../../shared/drawer.mjs';
import { unusualPrices } from './prices.mjs';
import { withNames } from './shift.mjs';
import { dayOfStays } from './stays.mjs';
import { kindRows, lineTotals, roomMoney, share, trueAmounts } from './reading.mjs';

export async function dayReport(store, { date: asked, shift: only } = {}, ctx) {
  const chosen = only ? await getOne(store, 'shift', only, 'Choose a shift.', 'shift') : null;
  const date = dayFrom(asked ?? chosen?.BusinessDate ?? (ctx && today(ctx)), 'date', 'report');
  if (chosen && chosen.BusinessDate !== date) fail('This shift belongs to another day.', 'shift');
  const where = { BusinessDate: date };
  const readShifts = async () => (chosen ? [chosen] : listAll(store, 'shift', { where }));
  const [money, posted, stays, unusual] = await Promise.all([
    readShifts().then((shifts) => moneyOf(store, shifts)), listAll(store, 'folioLine', { where, state: 'Posted' }), dayOfStays(store, date),
    listAll(store, 'staff').then((staff) => unusualPrices(store, date, staff)),
  ]);
  const lines = await trueAmounts(store, posted);
  const { nightsSold, revenue, averageRate } = roomMoney(lines);
  const { gross, otherDiscount, ...vat } = lineTotals(lines);
  return {
    date, shift: chosen?.id ?? null, ...money, chargesByKind: kindRows(lines), vat, rooms: { ...roomsOn(stays), nightsSold, revenue, averageRate },
    ...stays.lists, unusualPrices: unusual, capped: Boolean(money.capped || posted.capped || stays.capped || unusual.capped),
  };
}

async function moneyOf(store, shifts) {
  const ordered = [...shifts].sort((a, b) => cmp(a.OpenedAt, b.OpenedAt));
  const [figures, cashiers] = await Promise.all([Promise.all(ordered.map((shift) => drawerFigures(store, shift))), listAll(store, 'staff')]);
  const named = new Map(cashiers.map((p) => [p.id, p.Name]));
  const payments = figures.flatMap((f) => f.payments);
  const allClosed = ordered.length > 0 && ordered.every((s) => s.state === 'Closed');
  const total = moneyFigures(payments, sumOf(ordered, 'OpeningCash'), figures.flatMap((f) => f.takenOut));
  const countedCash = allClosed ? stored(sumOf(ordered, 'CountedCash')) : null;
  return {
    shifts: ordered.map((shift, i) => {
      const counted = shift.state === 'Closed' ? shift.CountedCash : null;
      return {
        id: shift.id, number: shift.Number, drawer: shift.Drawer, cashier: named.get(shift.Cashier) ?? '', state: shift.state, openingCash: shift.OpeningCash,
        expectedCash: figures[i].expectedCash, countedCash: counted, overShort: counted === null ? null : stored(dec(counted).sub(figures[i].expectedCash)),
      };
    }),
    ...total, countedCash, overShort: countedCash === null ? null : stored(dec(countedCash).sub(total.expectedCash)),
    payments: await withNames(store, payments), capped: figures.some((f) => f.capped),
  };
}

/** Occupied counts rooms whose guest did arrive that day, so a no show never makes a finished day look fuller. */
function roomsOn({ guest, tonight, bookings, isRoom }) {
  const held = tonight.filter((n) => isRoom.has(n.Room));
  const occupied = held.filter((n) => n.Hold === 'Guest' && ['InHouse', 'CheckedOut'].includes(bookings.get(n.Booking)?.state)).length;
  return { total: guest.length, blocked: held.filter((n) => n.Hold === 'Maintenance').length, occupied, occupancy: share(occupied, guest.length) };
}
