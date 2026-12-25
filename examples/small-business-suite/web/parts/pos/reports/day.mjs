// The day at the till on one page, and the printed ticket.
import { NOT_FOUND, between, byId, cmp, dec, getOne, listAll, orZero, stored, sumOf } from '../../inventory/commands/common.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { byKind, byMeans } from '../../hotel/reports/shift.mjs';
import { isCollectedOn } from '../../shared/collected.mjs';
import { dayFigures } from '../../shared/drawer.mjs';
import { isMoneyBack, loadSale, methodName, moneyIn } from '../commands/money.mjs';
import { discountOf } from '../commands/pricing.mjs';
import { cashierName, customerName, customersOf, figures, soldIn, vatSummary } from './sales.mjs';
import { drawerFigures } from './shift.mjs';

/**
 * { date }: sales, VAT, discounts, money by means, what went on account and what was collected, each shift in `drawers`, and the cash of all of them
 * together in `cash`, where money handed from shift to shift counts once. `check` says whether what was sold equals what was received, put on account, charged to rooms and released from deposits; it must be zero.
 */
export async function dayReport(store, { date }) {
  const day = { from: date, to: date };
  const [{ sales, all, lines }, payments, shifts, staff] = await Promise.all([soldIn(store, day), between(store, 'payment', day), listAll(store, 'shift', { where: { BusinessDate: date } }), listAll(store, 'staff')]);
  const own = payments.filter((p) => p.Sale && p.state === 'Posted');
  const known = byId(all);
  const isLater = (p) => p.Kind === 'Payment' && p.Seq > orZero(known.get(p.Sale)?.Tenders).toNumber();
  const collected = sumOf(own.filter(isLater), 'Amount');
  const onAccount = sumOf(own.filter((p) => p.MethodKind === 'OnCredit'), (p) => (isMoneyBack(p) ? dec(p.Amount).neg() : p.Amount));
  const toRooms = moneyIn(own.filter((p) => p.MethodKind === 'ToRoom'));
  const deposits = moneyIn(own.filter((p) => p.Kind === 'Deposit' || (isMoneyBack(p) && known.get(p.Sale)?.Kind !== 'Return')));
  const released = await releasedDeposits(store, sales);
  const figure = figures(lines);
  const named = byId(staff);
  const ordered = [...shifts].sort((a, b) => cmp(a.OpenedAt, b.OpenedAt) || cmp(a.Number ?? '', b.Number ?? ''));
  const counts = await Promise.all(ordered.map((shift) => drawerFigures(store, shift)));
  const drawers = ordered.map((shift, i) => {
    const { expected, cashIn, cashOut, takenOutCash } = counts[i];
    return {
      id: shift.id, number: shift.Number, drawer: shift.Drawer, cashier: named.get(shift.Cashier)?.Name ?? '', state: shift.state, opening: shift.OpeningCash, cashIn, cashOut, takenOut: takenOutCash,
      expected: expected.cash, counted: shift.CountedCash ?? null, overShort: shift.state === 'Closed' ? stored(dec(shift.CountedCash).sub(expected.cash)) : null,
    };
  });
  const count = (wanted) => all.filter(wanted).length;
  return {
    date,
    counts: {
      sales: sales.filter((s) => s.Kind !== 'Return').length, customers: customersOf(sales), returns: sales.filter((s) => s.Kind === 'Return').length, voided: count((s) => s.state === 'Voided'), parked: count((s) => s.state === 'Open' && s.Kind === 'Sale'),
    },
    ...figure, vatSummary: vatSummary(lines), byMeans: byMeans(own), byKind: byKind(own), money: stored(moneyIn(own).sub(toRooms)), toRooms: stored(toRooms),
    account: { added: stored(onAccount), collected: stored(collected) }, deposits: { net: stored(deposits), released: stored(released) }, drawers, cash: dayFigures(ordered, counts), saysVat: await saysVat(store, day, lines),
    check: stored(dec(figure.total).sub(moneyIn(own)).add(collected).add(deposits).sub(onAccount).sub(released)),
  };
}

async function releasedDeposits(store, sales) {
  const lists = await Promise.all(sales.filter((sale) => sale.Kind === 'Layaway').map((sale) => listAll(store, 'payment', { where: { Sale: sale.id, Kind: 'Deposit' }, state: 'Posted' })));
  return sumOf(lists.flat(), 'Amount');
}

/** Everything the 80 mm printout of a sale needs, already worked out: { sale }. It is not an official receipt, and says so. */
export async function ticket(store, { sale: id }) {
  const loaded = await loadSale(store, id);
  const { sale, lines, payments } = loaded;
  const [[business], customer, shift, methods] = await Promise.all([listAll(store, 'business'), sale.Customer ? store.get(sale.Customer) : null, getOne(store, 'shift', sale.Shift, 'The shift was not found.'), listAll(store, 'payMethod')]);
  const staff = await listAll(store, 'staff');
  const named = byId(methods);
  const posted = payments.filter((p) => p.state === 'Posted' || sale.state === 'Voided');
  const original = sale.ReturnOf ? await store.get(sale.ReturnOf) : null;
  const shown = lines.map((line) => ({
    description: line.Description, qty: line.Qty, unit: line.Unit, price: line.UnitPrice, gross: line.Gross, lessVat: line.LessVat, discount: stored(discountOf(line)), discountKind: line.DiscountKind,
    total: line.LineTotal, vatClass: line.VatRate > 0 ? 'V' : line.VatClass === 'ZeroRated' ? 'Z' : 'E',
  }));
  return {
    title: { Return: 'Return slip', Layaway: 'Layaway' }[sale.Kind] ?? 'Sales slip', notice: 'Not an official receipt', width: '80mm',
    business: business ? { name: business.Name, address: business.Address ?? '', phone: business.Phone ?? '', taxId: business.TaxId ?? '', footer: business.PrintFooter ?? '' } : null,
    number: sale.Number, state: sale.state, date: sale.BusinessDate, at: sale.CompletedAt ?? sale.OpenedAt, cashier: cashierName(staff, sale), drawer: shift.Drawer,
    customer: customerName(customer?.data) || sale.CustomerName || (sale.Customer ? NOT_FOUND : ''), returnOf: original?.data.Number ?? null, reason: sale.Reason ?? '', due: sale.DueDate ?? null,
    lines: shown, items: sumOf(lines, (line) => (line.Unit === 'kilo' ? 1 : line.Qty)).toNumber(),
    discountIds: [...new Map(lines.filter((line) => line.DiscountIds).map((line) => [line.DiscountIds, { kind: line.DiscountKind, id: line.DiscountIds, name: line.DiscountNames ?? '' }])).values()],
    totals: { gross: stored(sumOf(lines, 'Gross')), ...vatSummary(lines) }, saysVat: await saysVat(store, { from: sale.BusinessDate, to: sale.BusinessDate }, lines),
    payments: posted.map((p) => ({ kind: p.Kind, isLater: isCollectedOn(sale)(p), name: methodName(named, p), amount: p.Amount, tendered: p.Tendered ?? null, change: p.Change ?? null, reference: p.Reference ?? p.ChequeNumber ?? '' })),
    change: stored(sumOf(posted, 'Change')),
  };
}
