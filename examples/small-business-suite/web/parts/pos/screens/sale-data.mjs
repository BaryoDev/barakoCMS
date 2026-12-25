// The sales of some days as the list shows them, each with its money worked out once so that the list, its totals and the print agree.
import { dec, sum } from '../../../shell/kit.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { between, byId, listAll } from '../../inventory/commands/common.mjs';
import { discountOf } from '../commands/pricing.mjs';
import { cashierName } from '../reports/sales.mjs';
import { customerName, itemsIn, stateOf } from './common.mjs';
import { isMoneyBack, methodName } from '../commands/money.mjs';

export const COUNTED = ['Completed', 'Returned'];
export const isCounted = (sale) => COUNTED.includes(sale.state);

/** Money given back counts below zero, and money collected on an account later belongs to the day it came, not to the sale. */
const signed = (p) => (isMoneyBack(p) ? dec(p.Amount).neg() : dec(p.Amount));
const atTheSale = (sale) => (p) => p.Kind !== 'Payment' || sale.Tenders === undefined || p.Seq <= sale.Tenders;

const groupBy = (rows, field) => rows.reduce((all, row) => all.set(row[field], [...(all.get(row[field]) ?? []), row]), new Map());

export async function salesOf(store, range) {
  const [sales, lines, payments, staff, methods, customers] = await Promise.all([
    between(store, 'sale', range), between(store, 'saleLine', range), between(store, 'payment', range), listAll(store, 'staff'), listAll(store, 'payMethod'), listAll(store, 'customer'),
  ]);
  const [linesOf, paymentsOf] = [groupBy(lines, 'Sale'), groupBy(payments, 'Sale')];
  const [ways, known] = [byId(methods), byId(customers)];
  const rows = sales.filter((sale) => sale.state !== 'Open').map((sale) => {
    const own = linesOf.get(sale.id) ?? [];
    const paid = (paymentsOf.get(sale.id) ?? []).filter((p) => p.state === 'Posted' && atTheSale(sale)(p));
    return {
      ...sale, at: sale.CompletedAt ?? sale.OpenedAt, cashier: cashierName(staff, sale), customer: customerName(known.get(sale.Customer)) || sale.CustomerName || '', status: stateOf(sale),
      paid: paid.map((p) => ({ name: methodName(ways, p), amount: signed(p) })), methods: [...new Set((paymentsOf.get(sale.id) ?? []).filter(atTheSale(sale)).map((p) => methodName(ways, p)))].join(', '),
      delivery: sale.DeliverTo ? 'For delivery' : 'Taken in the shop', items: itemsIn(own), discount: sum(own.map(discountOf)), vat: sum(own.map((l) => l.VatAmount)), total: own.length ? sum(own.map((l) => l.LineTotal)) : dec(sale.Total ?? sale.Basket?.total ?? 0),
    };
  });
  return { rows, saysVat: await saysVat(store, range, lines), capped: Boolean(sales.capped || lines.capped || payments.capped) };
}

const YEARS_BACK = 5;

/** What a typed sale number can stand for: as written, or only its last digits in one of the last years. */
function numbersFor(typed, day) {
  const text = typed.trim().toUpperCase();
  const [digits] = text.match(/^(?:S-?)?(\d{1,6})$/)?.slice(1) ?? [];
  if (!digits) return [text];
  const year = Number(day.slice(0, 4));
  return [text, ...Array.from({ length: YEARS_BACK }, (_, i) => `S-${year - i}-${digits.padStart(6, '0')}`)];
}

/** Whether what is typed can be a sale number at all, and not a name. */
export const isNumberLike = (typed) => /^[a-z]{0,4}[-\s]?\d[\d-]*$/i.test(typed.trim());

/** The sales with this number on any day, the newest first, as the list shows them. */
export async function salesNumbered(store, typed, day) {
  const found = (await Promise.all(numbersFor(typed, day).map((Number) => listAll(store, 'sale', { where: { Number } })))).flat().filter((sale) => sale.state !== 'Open');
  const days = await Promise.all([...new Set(found.map((sale) => sale.BusinessDate))].map((date) => salesOf(store, { from: date, to: date })));
  const wanted = new Set(found.map((sale) => sale.id));
  return days.flatMap(({ rows }) => rows.filter((row) => wanted.has(row.id))).sort((a, b) => (a.at < b.at ? 1 : -1));
}

/** { count, total, methods: [[name, amount]] } of the sales that count. The methods add up to the total. */
export function totalsOf(rows) {
  const counted = rows.filter(isCounted);
  const total = sum(counted.map((r) => r.total));
  const methods = new Map();
  for (const { name, amount } of counted.flatMap((r) => r.paid)) methods.set(name, (methods.get(name) ?? dec(0)).add(amount));
  const rest = total.sub(sum([...methods.values()]));
  if (!rest.isZero()) methods.set('Paid earlier as deposits', rest);
  return { count: counted.filter((r) => r.Kind !== 'Return').length, returns: counted.filter((r) => r.Kind === 'Return').length, total, methods: [...methods] };
}
