// What customers owe, and the goods held for them.
import { byId, cmp, dec, getOne, listAll, stored, sumOf, today } from '../../inventory/commands/common.mjs';
import { ageOf, agesOf } from '../../inventory/ages.mjs';
import { owedOnAccount } from '../../shared/credit.mjs';
import { creditLeft, loadSale, openAccounts, positionOf } from '../commands/money.mjs';
import { customerName, group } from './sales.mjs';

/** Open sales on account at the end of a day, by customer and by how long they have been due: { date, customer }. */
export async function receivables(store, options, ctx) {
  const date = options?.date ?? today(ctx);
  const [accounts, customers] = await Promise.all([openAccounts(store, { customer: options?.customer, date }), listAll(store, 'customer')]);
  const named = byId(customers);
  const open = accounts.map((row) => ({ ...row, amount: row.owed, age: ageOf(row.sale.DueDate, date) }));
  const rows = group(open, (row) => row.sale.Customer).map(([id, list]) => ({
    customer: id, name: customerName(named.get(id)), phone: named.get(id)?.Phone ?? '', creditLimit: named.get(id)?.CreditLimit ?? null, ...agesOf(list),
    sales: list.map(({ sale, goods, money, owed, age }) => ({ id: sale.id, number: sale.Number, date: sale.BusinessDate, due: sale.DueDate ?? null, goods: stored(goods), paid: stored(money), owed: stored(owed), age })),
  }));
  return { date, rows: rows.sort((a, b) => cmp(a.name, b.name)), totals: agesOf(open), capped: accounts.capped };
}

/** The credit limit of one customer, what is owed now at the till and for stays, and what may still be bought on account: { customer }. Without a limit both are null. */
export async function customerCredit(store, { customer: id }) {
  const [customer, { owed, capped }] = await Promise.all([getOne(store, 'customer', id, 'Choose the customer.', 'customer'), owedOnAccount(store, id)]);
  const left = creditLeft(customer, owed);
  return { limit: customer.CreditLimit ?? null, owed: stored(owed), left: left && stored(left), capped };
}

/** Everything on account with one customer and a running balance: { customer, from, to }. */
export async function customerStatement(store, { customer, from = '0000-01-01', to = '9999-12-31' }) {
  const credits = await listAll(store, 'payment', { where: { Kind: 'OnAccount', Customer: customer }, state: 'Posted' });
  const sales = await Promise.all([...new Set(credits.map((row) => row.Sale))].filter(Boolean).map((id) => loadSale(store, id)));
  const row = (what, sign, number) => (p) => ({ id: p.id, at: p.PaidAt, date: p.BusinessDate, number: number ?? p.Number, what, reference: p.Reference ?? p.ChequeNumber ?? '', amount: dec(p.Amount).mul(sign) });
  const posted = (payments, wanted) => payments.filter((p) => p.state === 'Posted' && wanted(p));
  const all = sales.flatMap(({ sale, payments, returns }) => [
    ...posted(payments, (p) => p.Kind === 'OnAccount').map(row('Sale', 1, sale.Number)),
    ...posted(payments, (p) => p.Kind === 'Payment' && p.Seq > sale.Tenders).map(row('Payment', -1)),
    ...returns.flatMap((slip) => posted(slip.payments, (p) => p.MethodKind === 'OnCredit').map(row('Return', -1, slip.sale.Number))),
  ]).sort((a, b) => cmp(a.date, b.date) || cmp(a.at, b.at) || cmp(a.number, b.number));
  const opening = sumOf(all.filter((entry) => entry.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((entry) => entry.date >= from && entry.date <= to).map((entry) => {
    balance = balance.add(entry.amount);
    return { ...entry, amount: stored(entry.amount), balance: stored(balance) };
  });
  return { opening: stored(opening), rows, closing: stored(balance), capped: credits.capped };
}

/** Goods reserved and not yet released, with what was paid on them. */
export async function layaways(store) {
  const [open, customers] = await Promise.all([listAll(store, 'sale', { where: { Kind: 'Layaway' }, state: 'Open' }), listAll(store, 'customer')]);
  const named = byId(customers);
  const rows = await Promise.all(open.map(async (sale) => {
    const paid = positionOf(await loadSale(store, sale.id)).deposit;
    const { lines, total } = sale.Basket;
    return {
      id: sale.id, number: sale.Number, date: sale.BusinessDate, pickUpBy: sale.PickUpBy ?? null, customer: sale.Customer, name: customerName(named.get(sale.Customer)),
      lines, total, paid: stored(paid), left: stored(dec(total).sub(paid)),
    };
  }));
  return { rows, totals: { total: stored(sumOf(rows, 'total')), paid: stored(sumOf(rows, 'paid')), left: stored(sumOf(rows, 'left')) }, capped: open.capped };
}

export async function parkedTickets(store) {
  const open = await listAll(store, 'sale', { where: { Kind: 'Sale' }, state: 'Open' });
  const rows = open.map((sale) => ({
    id: sale.id, number: sale.Number, label: sale.Label ?? '', date: sale.BusinessDate, at: sale.OpenedAt, lines: sale.Basket?.lines ?? [], discount: sale.Basket?.discount ?? null, total: sale.Basket?.total ?? 0,
  }));
  return { rows, capped: open.capped };
}
