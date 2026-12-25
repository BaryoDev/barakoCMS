// One shift at the till. It is the same shift the front desk uses, so its money is added up by the same code.
import { byId, getOne, listAll } from '../../inventory/commands/common.mjs';
import { countedOf, differencesOf } from '../../hotel/reports/shift.mjs';
import { differencesInWords } from '../../hotel/commands/shifts.mjs';
import { markCollected } from '../../shared/collected.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { isMoneyBack, methodName } from '../commands/money.mjs';

export { drawerFigures };

/** One shift, open or closed: { shift }. The figures saved when it was closed are in `saved`. */
export async function shiftReport(store, { shift: id }) {
  const shift = await getOne(store, 'shift', id, 'Choose a shift.', 'shift');
  const [{ payments, ...figures }, staff, sales, methods] = await Promise.all([
    drawerFigures(store, shift), listAll(store, 'staff'), listAll(store, 'sale', { where: { Shift: shift.id } }), listAll(store, 'payMethod'),
  ]);
  const { expected } = figures;
  const cashier = byId(staff).get(shift.Cashier);
  const somebodyElse = (user) => (!user || user === cashier?.UserId ? '' : staff.find((p) => p.UserId === user)?.Name ?? 'Not in the staff list');
  const counted = countedOf(shift);
  const differences = differencesOf(counted, expected);
  const numbers = byId(sales);
  const named = byId(methods);
  const count = (kind, ...states) => sales.filter((sale) => (kind === 'Return') === (sale.Kind === 'Return') && states.includes(sale.state)).length;
  return {
    shift, cashier: cashier?.Name ?? '', closedBy: somebodyElse(shift.ClosedBy), opening: { cash: shift.OpeningCash, count: shift.OpeningCount ?? null }, ...figures, counted,
    countedCash: counted?.cash ?? null, overShort: differences?.cash ?? null, differences, differenceWords: differencesInWords(differences),
    sales: { count: count('Sale', 'Completed', 'Returned'), voided: count('Sale', 'Voided'), returns: count('Return', 'Completed'), parked: count('Sale', 'Open') },
    payments: (await markCollected(store, payments)).map((p) => ({ ...p, saleNumber: numbers.get(p.Sale)?.Number ?? p.saleNumber ?? '', methodName: methodName(named, p), paidOut: isMoneyBack(p), enteredBy: somebodyElse(p.EnteredBy) })),
    saved: shift.Report ?? null,
  };
}
