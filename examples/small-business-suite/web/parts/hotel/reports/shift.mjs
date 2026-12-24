// The money of one shift, worked out from its payments. Closing a shift and every cash report read the same figures.
import { cmp, dec, flat, getOne, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { isPaidOut, moneyBy } from '../commands/money.mjs';

export const MEANS = ['Cash', 'Card', 'Cheque', 'EWallet', 'BankTransfer', 'OnCredit', 'FromDeposit'];
const KINDS = ['Payment', 'Deposit', 'DepositUse', 'DepositReturn', 'Refund', 'OnAccount'];
const OTHER_MEANS = new Set(['EWallet', 'BankTransfer']);

/** payments are posted ones. OnCredit and FromDeposit are listed but are not money received. */
export function byMeans(payments) {
  return MEANS.map((means) => {
    const rows = payments.filter((p) => p.MethodKind === means);
    const paidOut = sumOf(rows.filter(isPaidOut), 'Amount');
    const received = sumOf(rows.filter((p) => !isPaidOut(p)), 'Amount');
    return { means, received: stored(received), paidOut: stored(paidOut), net: stored(received.sub(paidOut)), count: rows.length };
  }).filter((row) => row.count > 0);
}

export const byKind = (payments) => KINDS.map((kind) => {
  const rows = payments.filter((p) => p.Kind === kind);
  return { kind, amount: stored(sumOf(rows, 'Amount')), count: rows.length };
}).filter((row) => row.count > 0);

const amountOf = (payments, kind) => stored(sumOf(payments.filter((p) => p.Kind === kind), 'Amount'));

export function moneyFigures(payments, openingCash) {
  const cash = moneyBy(payments, (p) => p.MethodKind === 'Cash');
  return {
    openingCash: stored(openingCash), cashIn: stored(cash.received), cashOut: stored(cash.paidOut), expectedCash: stored(dec(openingCash).add(cash.net)),
    byMeans: byMeans(payments), byKind: byKind(payments), refunds: amountOf(payments, 'Refund'),
    deposits: { taken: amountOf(payments, 'Deposit'), used: amountOf(payments, 'DepositUse'), returned: amountOf(payments, 'DepositReturn') },
  };
}

/** What the drawer and the slips should come to when this shift is counted. */
export async function shiftFigures(store, shift) {
  const rows = await listAll(store, 'payment', { where: { Shift: shift.id }, state: 'Posted' });
  const payments = rows.sort((a, b) => cmp(a.PaidAt, b.PaidAt) || cmp(a.Number ?? '', b.Number ?? ''));
  const net = (wanted) => stored(moneyBy(payments, wanted).net);
  return {
    payments, capped: rows.capped, ...moneyFigures(payments, shift.OpeningCash),
    expected: {
      cash: stored(dec(shift.OpeningCash).add(moneyBy(payments, (p) => p.MethodKind === 'Cash').net)), card: net((p) => p.MethodKind === 'Card'),
      cheque: net((p) => p.MethodKind === 'Cheque'), other: net((p) => OTHER_MEANS.has(p.MethodKind)),
    },
    cheques: payments.filter((p) => p.MethodKind === 'Cheque').map((p) => ({ payment: p.id, number: p.ChequeNumber ?? '', bank: p.Bank ?? '', amount: stored(isPaidOut(p) ? dec(p.Amount).neg() : p.Amount) })),
  };
}

const difference = (counted, expected) => (counted === undefined || counted === null ? null : stored(dec(counted).sub(orZero(expected))));

export async function shiftReport(store, { shift: id }) {
  const shift = await getOne(store, 'shift', id, 'Choose a shift.', 'shift');
  const [{ payments, ...figures }, cashier] = await Promise.all([shiftFigures(store, shift), shift.Cashier ? store.get(shift.Cashier) : null]);
  const counted = shift.state === 'Closed' ? { cash: shift.CountedCash, card: shift.CountedCard ?? null, cheque: shift.CountedCheque ?? null, other: shift.CountedOther ?? null } : null;
  return {
    shift, cashier: cashier ? flat(cashier).Name : '', opening: { cash: shift.OpeningCash, count: shift.OpeningCount ?? null }, ...figures, counted,
    countedCash: counted ? counted.cash : null, overShort: counted ? difference(counted.cash, figures.expected.cash) : null,
    differences: counted && { cash: difference(counted.cash, figures.expected.cash), card: difference(counted.card, figures.expected.card), cheque: difference(counted.cheque, figures.expected.cheque), other: difference(counted.other, figures.expected.other) },
    payments: await withNames(store, payments), saved: shift.Report ?? null,
  };
}

/** Each payment once, with the booking number, the guest and the way it was paid. */
export async function withNames(store, payments) {
  const ids = [...new Set(payments.map((p) => p.Booking).filter(Boolean))];
  const [bookings, methods] = await Promise.all([Promise.all(ids.map((id) => store.get(id))), listAll(store, 'payMethod')]);
  const booked = new Map(bookings.filter(Boolean).map((b) => [b.id, flat(b)]));
  const named = new Map(methods.map((m) => [m.id, m.Name]));
  return payments.map((p) => ({
    ...p, bookingNumber: booked.get(p.Booking)?.Number ?? '', guest: booked.get(p.Booking)?.GuestName ?? '', methodName: named.get(p.Method) ?? p.MethodKind, paidOut: isPaidOut(p),
  }));
}
