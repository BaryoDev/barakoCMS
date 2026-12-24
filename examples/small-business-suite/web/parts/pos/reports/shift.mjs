// One shift at the till. It is the same shift the front desk uses, so its money is added up by the same code.
import { byId, dec, getOne, isBlank, listAll, stored } from '../../inventory/commands/common.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { isMoneyBack, methodName } from '../commands/money.mjs';

export { drawerFigures };

const difference = (counted, expected) => (isBlank(counted) ? null : stored(dec(counted).sub(expected)));

/** One shift, open or closed: { shift }. The figures saved when it was closed are in `saved`. */
export async function shiftReport(store, { shift: id }) {
  const shift = await getOne(store, 'shift', id, 'Choose a shift.', 'shift');
  const [{ payments, ...figures }, staff, sales, methods] = await Promise.all([
    drawerFigures(store, shift), listAll(store, 'staff'), listAll(store, 'sale', { where: { Shift: shift.id } }), listAll(store, 'payMethod'),
  ]);
  const { expected } = figures;
  const cashier = byId(staff).get(shift.Cashier);
  const somebodyElse = (user) => (!user || user === cashier?.UserId ? '' : staff.find((p) => p.UserId === user)?.Name ?? 'Not in the staff list');
  const closed = shift.state === 'Closed';
  const counted = closed ? { cash: shift.CountedCash, card: shift.CountedCard ?? null, cheque: shift.CountedCheque ?? null, other: shift.CountedOther ?? null } : null;
  const numbers = byId(sales);
  const named = byId(methods);
  const count = (kind, ...states) => sales.filter((sale) => (kind === 'Return') === (sale.Kind === 'Return') && states.includes(sale.state)).length;
  return {
    shift, cashier: cashier?.Name ?? '', closedBy: somebodyElse(shift.ClosedBy), opening: { cash: shift.OpeningCash, count: shift.OpeningCount ?? null }, ...figures, counted,
    countedCash: counted?.cash ?? null, overShort: closed ? difference(shift.CountedCash, expected.cash) : null,
    differences: counted && Object.fromEntries(Object.entries(counted).map(([means, amount]) => [means, difference(amount, expected[means])])),
    sales: { count: count('Sale', 'Completed', 'Returned'), voided: count('Sale', 'Voided'), returns: count('Return', 'Completed'), parked: count('Sale', 'Open') },
    payments: payments.map((p) => ({ ...p, saleNumber: numbers.get(p.Sale)?.Number ?? '', methodName: methodName(named, p), paidOut: isMoneyBack(p), enteredBy: somebodyElse(p.EnteredBy) })),
    saved: shift.Report ?? null,
  };
}
