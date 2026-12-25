// One shift at the front desk, open or closed.
import { markCollected } from '../../shared/collected.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { dec, flat, getOne, listAll, orZero, stored } from '../commands/common.mjs';
import { isPaidOut } from '../commands/money.mjs';
import { differencesInWords, differencesOf as compare } from '../commands/shifts.mjs';

export { MEANS, byKind, byMeans, moneyFigures } from '../../shared/drawer.mjs';

const difference = (counted, expected) => (counted === undefined || counted === null ? null : stored(dec(counted).sub(orZero(expected))));

/** What was counted at closing, or nothing while the shift is open. A slip that was not counted is null. */
export const countedOf = (shift) => (shift.state !== 'Closed' ? null : { cash: shift.CountedCash ?? null, card: shift.CountedCard ?? null, cheque: shift.CountedCheque ?? null, other: shift.CountedOther ?? null });
export const differencesOf = (counted, expected) => counted && compare(counted, expected);

export async function shiftReport(store, { shift: id }) {
  const shift = await getOne(store, 'shift', id, 'Choose a shift.', 'shift');
  const [{ payments, ...figures }, cashier] = await Promise.all([drawerFigures(store, shift), shift.Cashier ? store.get(shift.Cashier) : null]);
  const counted = countedOf(shift);
  return {
    shift, cashier: cashier ? flat(cashier).Name : '', opening: { cash: shift.OpeningCash, count: shift.OpeningCount ?? null }, ...figures, counted,
    countedCash: counted ? counted.cash : null, overShort: counted ? difference(counted.cash, figures.expected.cash) : null,
    differences: differencesOf(counted, figures.expected), differenceWords: differencesInWords(differencesOf(counted, figures.expected)),
    payments: await withNames(store, payments), saved: shift.Report ?? null,
  };
}

/** Each payment once, with the booking number, the guest and the way it was paid. */
export async function withNames(store, payments) {
  const ids = [...new Set(payments.map((p) => p.Booking).filter(Boolean))];
  const [marked, bookings, methods] = await Promise.all([markCollected(store, payments), Promise.all(ids.map((id) => store.get(id))), listAll(store, 'payMethod')]);
  const booked = new Map(bookings.filter(Boolean).map((b) => [b.id, flat(b)]));
  const named = new Map(methods.map((m) => [m.id, m.Name]));
  return marked.map((p) => ({
    ...p, bookingNumber: booked.get(p.Booking)?.Number ?? '', guest: booked.get(p.Booking)?.GuestName ?? '', methodName: named.get(p.Method) ?? p.MethodKind, paidOut: isPaidOut(p),
  }));
}
