// The day at the till on one page, and the printed ticket.
import { between, byId, dec, flat, getOne, listAll, orZero, stored, sumOf } from '../../inventory/commands/common.mjs';
import { byKind, byMeans } from '../../hotel/reports/shift.mjs';
import { isMoneyBack, loadSale, moneyIn } from '../commands/money.mjs';
import { discountOf } from '../commands/pricing.mjs';
import { customerName, customersOf, figures, soldIn, vatSummary } from './sales.mjs';
import { drawerFigures } from './shift.mjs';

/**
 * { date }: sales, VAT, discounts, money by means, what went on account and what was collected, and each drawer. `check` says whether what was sold
 * equals what was received, put on account and released from deposits; it must be zero.
 */
export async function dayReport(store, { date }) {
  const day = { from: date, to: date };
  const [{ sales, all, lines, capped }, payments, shifts, staff] = await Promise.all([soldIn(store, day), between(store, 'payment', day), listAll(store, 'shift', { where: { BusinessDate: date } }), listAll(store, 'staff')]);
  const own = payments.filter((p) => p.Sale && p.state === 'Posted');
  const known = byId(all);
  const isLater = (p) => p.Kind === 'Payment' && p.Seq > orZero(known.get(p.Sale)?.Tenders).toNumber();
  const collected = sumOf(own.filter(isLater), 'Amount');
  const onAccount = sumOf(own.filter((p) => p.MethodKind === 'OnCredit'), (p) => (isMoneyBack(p) ? dec(p.Amount).neg() : p.Amount));
  const deposits = moneyIn(own.filter((p) => p.Kind === 'Deposit' || (isMoneyBack(p) && known.get(p.Sale)?.Kind !== 'Return')));
  const released = await releasedDeposits(store, sales);
  const figure = figures(lines);
  const named = byId(staff);
  const drawers = await Promise.all(shifts.reverse().map(async (shift) => {
    const { expected, cashIn, cashOut, takenOutCash } = await drawerFigures(store, shift);
    return {
      id: shift.id, number: shift.Number, drawer: shift.Drawer, cashier: named.get(shift.Cashier)?.Name ?? '', state: shift.state, opening: shift.OpeningCash, cashIn, cashOut, takenOut: takenOutCash,
      expected: expected.cash, counted: shift.CountedCash ?? null, overShort: shift.state === 'Closed' ? stored(dec(shift.CountedCash).sub(expected.cash)) : null,
    };
  }));
  const count = (wanted) => all.filter(wanted).length;
  return {
    date,
    counts: {
      sales: sales.filter((s) => s.Kind !== 'Return').length, customers: customersOf(sales), returns: sales.filter((s) => s.Kind === 'Return').length, voided: count((s) => s.state === 'Voided'), parked: count((s) => s.state === 'Open' && s.Kind === 'Sale'),
    },
    ...figure, vatSummary: vatSummary(lines), byMeans: byMeans(own), byKind: byKind(own), money: stored(moneyIn(own)),
    account: { added: stored(onAccount), collected: stored(collected) }, deposits: { net: stored(deposits), released: stored(released) }, drawers,
    check: stored(dec(figure.total).sub(moneyIn(own)).add(collected).add(deposits).sub(onAccount).sub(released)), capped: Boolean(capped || payments.capped),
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
  const cashier = await store.get(sale.Cashier);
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
    number: sale.Number, state: sale.state, date: sale.BusinessDate, at: sale.CompletedAt ?? sale.OpenedAt, cashier: cashier ? flat(cashier).Name : '', drawer: shift.Drawer,
    customer: customerName(customer?.data) || sale.CustomerName || '', returnOf: original?.data.Number ?? null, reason: sale.Reason ?? '', due: sale.DueDate ?? null,
    lines: shown, items: sumOf(lines, (line) => (line.Unit === 'kilo' ? 1 : line.Qty)).toNumber(),
    discountIds: [...new Map(lines.filter((line) => line.DiscountIds).map((line) => [line.DiscountIds, { kind: line.DiscountKind, id: line.DiscountIds, name: line.DiscountNames ?? '' }])).values()],
    totals: { gross: stored(sumOf(lines, 'Gross')), ...vatSummary(lines) },
    payments: posted.map((p) => ({ kind: p.Kind, name: named.get(p.Method)?.Name ?? p.MethodKind, amount: p.Amount, tendered: p.Tendered ?? null, change: p.Change ?? null, reference: p.Reference ?? p.ChequeNumber ?? '' })),
    change: stored(sumOf(posted, 'Change')),
  };
}
