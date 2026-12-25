// What customers owe, and the goods held for them.
import { byId, cmp, dec, getOne, listAll, nameFrom, namedBy, stored, sumOf, today } from '../../inventory/commands/common.mjs';
import { ageOf, agesOf } from '../../inventory/ages.mjs';
import { owedOnAccount } from '../../shared/credit.mjs';
import { heldTickets, openLayaways } from '../../shared/open-sales.mjs';
import { creditLeft, moneyIn } from '../commands/money.mjs';
import { openAccounts } from '../open-accounts.mjs';
import { customerName, group } from './sales.mjs';

/** Open sales on account at the end of a day, by customer and by how long they have been due: { date, customer }. */
export async function receivables(store, options, ctx) {
  const date = options?.date ?? today(ctx);
  const accounts = await openAccounts(store, { customer: options?.customer, date });
  const named = await namedBy(store, 'customer', accounts.map((row) => row.sale.Customer));
  const open = accounts.map((row) => ({ ...row, amount: row.owed, age: ageOf(row.sale.DueDate, date) }));
  const rows = group(open, (row) => row.sale.Customer).map(([id, list]) => ({
    customer: id, name: nameFrom(named, id, customerName), phone: named.get(id)?.Phone ?? '', creditLimit: named.get(id)?.CreditLimit ?? null, ...agesOf(list),
    sales: list.map(({ sale, goods, money, owed, age }) => ({ id: sale.id, number: sale.Number, date: sale.BusinessDate, due: sale.DueDate ?? null, goods: stored(goods), paid: stored(money), owed: stored(owed), age })),
  }));
  return { date, rows: rows.sort((a, b) => cmp(a.name, b.name)), totals: agesOf(open) };
}

/** The credit limit of one customer, what is owed now at the till and for stays, and what may still be bought on account: { customer }. Without a limit both are null. */
export async function customerCredit(store, { customer: id }) {
  const [customer, { owed }] = await Promise.all([getOne(store, 'customer', id, 'Choose the customer.', 'customer'), owedOnAccount(store, id)]);
  const left = creditLeft(customer, owed);
  return { limit: customer.CreditLimit ?? null, owed: stored(owed), left: left && stored(left) };
}

/** Everything on account with one customer and a running balance: { customer, from, to }. */
export async function customerStatement(store, { customer, from = '0000-01-01', to = '9999-12-31' }) {
  const [payments, listed] = await Promise.all([listAll(store, 'payment', { where: { Customer: customer }, state: 'Posted' }), listAll(store, 'sale', { where: { Customer: customer } })]);
  const bySale = new Map(group(payments, (p) => p.Sale));
  const charged = [...new Set(payments.filter((p) => p.Kind === 'OnAccount' && p.Sale).map((p) => p.Sale))];
  const known = byId(listed);
  const others = await namedBy(store, 'sale', charged.filter((id) => !known.has(id)));
  const row = (what, sign, number) => (p) => ({ id: p.id, at: p.PaidAt, date: p.BusinessDate, number: number ?? p.Number, what, reference: p.Reference ?? p.ChequeNumber ?? '', amount: dec(p.Amount).mul(sign) });
  const paidOn = (id, wanted) => (bySale.get(id) ?? []).filter(wanted);
  const slips = new Map(group(listed.filter((sale) => sale.ReturnOf && sale.state === 'Completed'), (sale) => sale.ReturnOf));
  const all = charged.map((id) => known.get(id) ?? others.get(id)).flatMap((sale) => [
    ...paidOn(sale.id, (p) => p.Kind === 'OnAccount').map(row('Sale', 1, sale.Number)),
    ...paidOn(sale.id, (p) => p.Kind === 'Payment' && p.Seq > sale.Tenders).map(row('Payment', -1)),
    ...(slips.get(sale.id) ?? []).flatMap((slip) => paidOn(slip.id, (p) => p.MethodKind === 'OnCredit').map(row('Return', -1, slip.Number))),
  ]).sort((a, b) => cmp(a.date, b.date) || cmp(a.at, b.at) || cmp(a.number, b.number));
  const opening = sumOf(all.filter((entry) => entry.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((entry) => entry.date >= from && entry.date <= to).map((entry) => {
    balance = balance.add(entry.amount);
    return { ...entry, amount: stored(entry.amount), balance: stored(balance) };
  });
  return { opening: stored(opening), rows, closing: stored(balance) };
}

/** Goods reserved and not yet released, with what was paid on them. */
export async function layaways(store) {
  const open = await openLayaways(store);
  const named = await namedBy(store, 'customer', open.map((sale) => sale.Customer));
  const rows = await Promise.all(open.map(async (sale) => {
    // Nothing is handed over yet and nothing came back, so the money is all there is.
    const paid = moneyIn(await listAll(store, 'payment', { where: { Sale: sale.id } }));
    const { lines, total } = sale.Basket;
    return {
      id: sale.id, number: sale.Number, date: sale.BusinessDate, pickUpBy: sale.PickUpBy ?? null, customer: sale.Customer, name: nameFrom(named, sale.Customer, customerName),
      lines, total, paid: stored(paid), left: stored(dec(total).sub(paid)),
    };
  }));
  return { rows, totals: { total: stored(sumOf(rows, 'total')), paid: stored(sumOf(rows, 'paid')), left: stored(sumOf(rows, 'left')) } };
}

export async function parkedTickets(store) {
  const rows = (await heldTickets(store)).map((sale) => ({
    id: sale.id, number: sale.Number, label: sale.Label ?? '', date: sale.BusinessDate, at: sale.OpenedAt, lines: sale.Basket?.lines ?? [], discount: sale.Basket?.discount ?? null, total: sale.Basket?.total ?? 0,
  }));
  return { rows };
}
