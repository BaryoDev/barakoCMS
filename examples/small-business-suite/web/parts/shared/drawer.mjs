// The money of one shift. The front desk and the till can share a drawer, so both add it up here: what guests and customers paid, less
// change, refunds and whatever was taken out for suppliers, vouchers and the bank.
import { CODES } from '../books/chart.mjs';
import { cmp, dec, fail, listAll, peso, stored, sumOf } from '../hotel/commands/common.mjs';
import { isPaidOut, moneyBy } from '../hotel/commands/money.mjs';

export const MEANS = ['Cash', 'Card', 'Cheque', 'EWallet', 'BankTransfer', 'OnCredit', 'FromDeposit', 'ToRoom'];
const KINDS = ['Payment', 'Deposit', 'DepositUse', 'DepositReturn', 'Refund', 'OnAccount'];
const OTHER_MEANS = new Set(['EWallet', 'BankTransfer']);

/** payments are posted ones. OnCredit, FromDeposit and ToRoom are listed but are not money received. */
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

const opposite = (row) => ({ ...row, amount: stored(dec(row.amount).neg()) });

/**
 * Opening cash, plus cash in, less cash out to guests, less cash taken out for other things, is the cash expected. Among the other things an amount below
 * zero came in, such as a payment for a project: it is cash received like any other, and `putIn` lists it.
 */
export function moneyFigures(own, openingCash, others = []) {
  const takenOut = others.filter((row) => row.amount >= 0);
  const putIn = others.filter((row) => row.amount < 0).map(opposite);
  const payments = [...own, ...putIn.map((row) => ({ Kind: 'Payment', MethodKind: 'Cash', Amount: row.amount }))];
  const cash = moneyBy(payments, (p) => p.MethodKind === 'Cash');
  const less = outOf(takenOut, 'cash');
  return {
    openingCash: stored(openingCash), cashIn: stored(cash.received), cashOut: stored(cash.paidOut), takenOut, putIn, takenOutCash: stored(less),
    expectedCash: stored(dec(openingCash).add(cash.net).sub(less)), byMeans: byMeans(payments), byKind: byKind(payments), refunds: amountOf(payments, 'Refund'),
    deposits: { taken: amountOf(payments, 'Deposit'), used: amountOf(payments, 'DepositUse'), returned: amountOf(payments, 'DepositReturn') },
  };
}

const DRAWER = { cash: CODES.cash, cheque: CODES.chequesOnHand };
const TAKEN_OUT = [
  { type: 'supplierPayment', what: 'Supplier', isFrom: (row, means) => means === 'cash' && row.MethodKind === 'Cash' },
  { type: 'cashVoucher', what: 'Voucher', isFrom: (row, means) => row.PaidFrom === DRAWER[means] },
  { type: 'bankDeposit', what: 'Bank deposit', isFrom: (row, means) => row.FromAccount === DRAWER[means] },
  { type: 'projectCost', what: 'Project cost', isFrom: (row, means) => means === 'cash' && row.PaidFrom === 'Cash', amountOf: (row) => row.Paid },
  { type: 'projectEntry', what: 'Project client', isFrom: (row, means) => means === 'cash' && row.MethodKind === 'Cash', amountOf: (row) => stored(dec(row.Collected || 0).neg()) },
];

/** A small package may not have these types. A type that is there but may not be read is refused, because leaving it out would show a wrong amount. */
async function takenOutOf(store, shift) {
  const lists = await Promise.all(TAKEN_OUT.filter(({ type }) => store.definition(type)).map(async ({ type, what, isFrom, amountOf: paid = (row) => row.Amount }) => {
    if (!store.can('read', type)) fail(`You may not see "${store.definition(type).displayName ?? type}", so this drawer cannot be added up. Ask the owner.`, 'shift');
    const rows = await listAll(store, type, { where: { Shift: shift.id }, ...(store.definition(type).lifecycle && { state: 'Posted' }) });
    return rows.flatMap((row) => Object.keys(DRAWER).filter((means) => isFrom(row, means)).map((means) => ({ id: row.id, number: row.Number, what, means, amount: paid(row), note: row.Payee ?? row.Note ?? row.Description ?? '' })));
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

/** Cash that goes out of a drawer that never held it was taken from another drawer, or written down by mistake. The cash is gone either way, so this only says so. */
export async function drawerWarnings(store, shift, method, amount) {
  if (method.Kind !== 'Cash') return [];
  const { expected, capped } = await drawerFigures(store, shift);
  const left = dec(expected.cash).sub(amount);
  return capped || left.cmp(0) >= 0 ? [] : [`By what is written down, ${peso(left.neg())} more cash went out of this drawer than was in it. Check that the money came out of this drawer.`];
}

const nameOf = (shift) => String(shift.Drawer ?? '').trim().replace(/\s+/g, ' ').toLowerCase();
/** The store lets one shift at a time be open in a drawer, but it takes a name that is written differently for another drawer. */
const comesAfter = (last, next) => last.state === 'Closed' && nameOf(last) === nameOf(next) && (last.Drawer === next.Drawer || last.ClosedAt <= next.OpenedAt);

/**
 * Shifts of one day as one. What a shift hands to the next in the same drawer is the same cash and counts once. When the next one opens with less or
 * more than was counted, the difference was taken out or put in between them. figures are the drawerFigures of the shifts, both in order of opening.
 */
export function dayFigures(shifts, figures) {
  const drawers = [];
  const handovers = [];
  for (const shift of shifts) {
    const drawer = drawers.find((one) => comesAfter(one.at(-1), shift));
    if (!drawer) { drawers.push([shift]); continue; }
    const last = drawer.at(-1);
    handovers.push({ drawer: shift.Drawer, from: last.Number, to: shift.Number, counted: last.CountedCash, opened: shift.OpeningCash, change: stored(dec(shift.OpeningCash).sub(last.CountedCash)) });
    drawer.push(shift);
  }
  const money = moneyFigures(figures.flatMap((f) => f.payments), sumOf(drawers.map(([first]) => first), 'OpeningCash'), figures.flatMap((f) => [...f.takenOut, ...f.putIn.map(opposite)]));
  const added = sumOf(handovers.filter((h) => h.change > 0), 'change');
  const taken = sumOf(handovers.filter((h) => h.change < 0), 'change').neg();
  const expected = dec(money.expectedCash).sub(taken).add(added);
  const counted = shifts.length > 0 && shifts.every((shift) => shift.state === 'Closed') ? sumOf(drawers.map((all) => all.at(-1)), 'CountedCash') : null;
  return {
    ...money, handovers, handedOver: stored(sumOf(handovers, (h) => dec(h.counted).min(h.opened))), takenBetween: stored(taken), addedBetween: stored(added),
    expectedCash: stored(expected), countedCash: counted && stored(counted), overShort: counted && stored(counted.sub(expected)),
  };
}
