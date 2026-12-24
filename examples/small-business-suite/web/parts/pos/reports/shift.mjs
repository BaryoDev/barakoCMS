// The money of a shift at the till. It is the same shift the front desk uses, so the payments are added up by the same code; here the money
// taken out of the drawer for suppliers, vouchers and the bank is counted too.
import { CODES } from '../../books/chart.mjs';
import { byId, dec, flat, getOne, has, isBlank, listAll, stored, sumOf } from '../../inventory/commands/common.mjs';
import { shiftFigures } from '../../hotel/reports/shift.mjs';

const TAKEN_OUT = [
  { type: 'supplierPayment', what: 'Supplier', isFrom: (row, means) => means === 'cash' && row.MethodKind === 'Cash' },
  { type: 'cashVoucher', what: 'Voucher', isFrom: (row, means) => row.PaidFrom === DRAWER[means] },
  { type: 'bankDeposit', what: 'Bank deposit', isFrom: (row, means) => row.FromAccount === DRAWER[means] },
];
const DRAWER = { cash: CODES.cash, cheque: CODES.chequesOnHand };

export async function takenOut(store, shift) {
  const lists = await Promise.all(TAKEN_OUT.filter(({ type }) => has(store, type)).map(async ({ type, what, isFrom }) => {
    const rows = await listAll(store, type, { where: { Shift: shift.id }, state: 'Posted' });
    return rows.flatMap((row) => Object.keys(DRAWER).filter((means) => isFrom(row, means)).map((means) => ({ id: row.id, number: row.Number, what, means, amount: row.Amount, note: row.Payee ?? row.Note ?? '' })));
  }));
  return lists.flat();
}

/** What should be in the drawer now: opening cash and money received, less change, refunds and money taken out. */
export async function drawerFigures(store, shift) {
  const [figures, out] = await Promise.all([shiftFigures(store, shift), takenOut(store, shift)]);
  const less = (means) => sumOf(out.filter((row) => row.means === means), 'amount');
  const expected = { ...figures.expected, cash: stored(dec(figures.expected.cash).sub(less('cash'))), cheque: stored(dec(figures.expected.cheque).sub(less('cheque'))) };
  return { ...figures, expected, expectedCash: expected.cash, takenOut: out, takenOutCash: stored(less('cash')) };
}

const difference = (counted, expected) => (isBlank(counted) ? null : stored(dec(counted).sub(expected)));

/** One shift, open or closed: { shift }. The figures saved when it was closed are in `saved`. */
export async function shiftReport(store, { shift: id }) {
  const shift = await getOne(store, 'shift', id, 'Choose a shift.', 'shift');
  const [{ payments, ...figures }, cashier, sales, methods] = await Promise.all([
    drawerFigures(store, shift), store.get(shift.Cashier), listAll(store, 'sale', { where: { Shift: shift.id } }), listAll(store, 'payMethod'),
  ]);
  const { expected } = figures;
  const closed = shift.state === 'Closed';
  const counted = closed ? { cash: shift.CountedCash, card: shift.CountedCard ?? null, cheque: shift.CountedCheque ?? null, other: shift.CountedOther ?? null } : null;
  const numbers = byId(sales);
  const named = byId(methods);
  const count = (kind, ...states) => sales.filter((sale) => (kind === 'Return') === (sale.Kind === 'Return') && states.includes(sale.state)).length;
  return {
    shift, cashier: cashier ? flat(cashier).Name : '', opening: { cash: shift.OpeningCash, count: shift.OpeningCount ?? null }, ...figures, counted,
    countedCash: counted?.cash ?? null, overShort: closed ? difference(shift.CountedCash, expected.cash) : null,
    differences: counted && Object.fromEntries(Object.entries(counted).map(([means, amount]) => [means, difference(amount, expected[means])])),
    sales: { count: count('Sale', 'Completed', 'Returned'), voided: count('Sale', 'Voided'), returns: count('Return', 'Completed'), parked: count('Sale', 'Open') },
    payments: payments.map((p) => ({ ...p, saleNumber: numbers.get(p.Sale)?.Number ?? '', methodName: named.get(p.Method)?.Name ?? p.MethodKind, paidOut: p.Kind === 'Refund' })),
    saved: shift.Report ?? null,
  };
}
