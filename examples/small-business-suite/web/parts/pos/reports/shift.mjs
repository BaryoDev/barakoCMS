// One shift at the till. It is the same shift the front desk uses, so its money is added up by the same code.
import { byId, dec, flat, getOne, isBlank, listAll, stored } from '../../inventory/commands/common.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { isMoneyBack } from '../commands/money.mjs';

export { drawerFigures };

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
    payments: payments.map((p) => ({ ...p, saleNumber: numbers.get(p.Sale)?.Number ?? '', methodName: named.get(p.Method)?.Name ?? p.MethodKind, paidOut: isMoneyBack(p) })),
    saved: shift.Report ?? null,
  };
}
