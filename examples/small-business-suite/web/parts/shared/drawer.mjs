// The money of one shift. The front desk and the till can share a drawer, so both add it up here: what guests and customers paid, less
// change, refunds and whatever was taken out for suppliers, vouchers and the bank.
import { CODES } from '../books/chart.mjs';
import { cmp, dec, fail, listAll, stored, sumOf } from '../hotel/commands/common.mjs';
import { isPaidOut, moneyBy } from '../hotel/commands/money.mjs';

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
const outOf = (takenOut, means) => sumOf(takenOut.filter((row) => row.means === means), 'amount');

/** Opening cash, plus cash in, less cash out to guests, less cash taken out for other things, is the cash expected. */
export function moneyFigures(payments, openingCash, takenOut = []) {
  const cash = moneyBy(payments, (p) => p.MethodKind === 'Cash');
  const less = outOf(takenOut, 'cash');
  return {
    openingCash: stored(openingCash), cashIn: stored(cash.received), cashOut: stored(cash.paidOut), takenOut, takenOutCash: stored(less),
    expectedCash: stored(dec(openingCash).add(cash.net).sub(less)), byMeans: byMeans(payments), byKind: byKind(payments), refunds: amountOf(payments, 'Refund'),
    deposits: { taken: amountOf(payments, 'Deposit'), used: amountOf(payments, 'DepositUse'), returned: amountOf(payments, 'DepositReturn') },
  };
}

const DRAWER = { cash: CODES.cash, cheque: CODES.chequesOnHand };
const TAKEN_OUT = [
  { type: 'supplierPayment', what: 'Supplier', isFrom: (row, means) => means === 'cash' && row.MethodKind === 'Cash' },
  { type: 'cashVoucher', what: 'Voucher', isFrom: (row, means) => row.PaidFrom === DRAWER[means] },
  { type: 'bankDeposit', what: 'Bank deposit', isFrom: (row, means) => row.FromAccount === DRAWER[means] },
];

/** A small package may not have these types. A type that is there but may not be read is refused, because leaving it out would show a wrong amount. */
async function takenOutOf(store, shift) {
  const lists = await Promise.all(TAKEN_OUT.filter(({ type }) => store.definition(type)).map(async ({ type, what, isFrom }) => {
    if (!store.can('read', type)) fail(`You may not see "${store.definition(type).displayName ?? type}", so this drawer cannot be added up. Ask the owner.`, 'shift');
    const rows = await listAll(store, type, { where: { Shift: shift.id }, state: 'Posted' });
    return rows.flatMap((row) => Object.keys(DRAWER).filter((means) => isFrom(row, means)).map((means) => ({ id: row.id, number: row.Number, what, means, amount: row.Amount, note: row.Payee ?? row.Note ?? '' })));
  }));
  return lists.flat();
}

/** What the drawer and the slips should come to when this shift is counted. */
export async function drawerFigures(store, shift) {
  const [rows, takenOut] = await Promise.all([listAll(store, 'payment', { where: { Shift: shift.id }, state: 'Posted' }), takenOutOf(store, shift)]);
  const payments = rows.sort((a, b) => cmp(a.PaidAt, b.PaidAt) || cmp(a.Number ?? '', b.Number ?? ''));
  const net = (wanted) => moneyBy(payments, wanted).net;
  const figures = moneyFigures(payments, shift.OpeningCash, takenOut);
  return {
    payments, capped: rows.capped, ...figures,
    expected: {
      cash: figures.expectedCash, card: stored(net((p) => p.MethodKind === 'Card')), cheque: stored(net((p) => p.MethodKind === 'Cheque').sub(outOf(takenOut, 'cheque'))),
      other: stored(net((p) => OTHER_MEANS.has(p.MethodKind))),
    },
    cheques: payments.filter((p) => p.MethodKind === 'Cheque').map((p) => ({ payment: p.id, number: p.ChequeNumber ?? '', bank: p.Bank ?? '', amount: stored(isPaidOut(p) ? dec(p.Amount).neg() : p.Amount) })),
  };
}
