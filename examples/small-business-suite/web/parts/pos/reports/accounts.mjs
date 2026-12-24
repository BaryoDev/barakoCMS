// What customers owe, and the goods held for them.
import { byId, cmp, dec, listAll, stored, sumOf, today } from '../../inventory/commands/common.mjs';
import { ageOf, agesOf } from '../../inventory/ages.mjs';
import { loadSale, openAccounts, positionOf } from '../commands/money.mjs';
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

/** Everything on account with one customer and a running balance: { customer, from, to }. */
export async function customerStatement(store, { customer, from = '0000-01-01', to = '9999-12-31' }) {
  const credits = await listAll(store, 'payment', { where: { Kind: 'OnAccount', Customer: customer }, state: 'Posted' });
  const sales = await Promise.all([...new Set(credits.map((row) => row.Sale))].filter(Boolean).map((id) => loadSale(store, id)));
  const all = sales.flatMap(({ sale, payments, returns }) => [
    ...payments.filter((p) => p.state === 'Posted' && p.Kind === 'OnAccount').map((p) => ({ id: p.id, at: p.PaidAt, date: p.BusinessDate, number: sale.Number, what: 'Sale', reference: '', amount: dec(p.Amount) })),
    ...payments.filter((p) => p.state === 'Posted' && p.Kind === 'Payment' && p.Seq > sale.Tenders).map((p) => ({ id: p.id, at: p.PaidAt, date: p.BusinessDate, number: p.Number, what: 'Payment', reference: p.Reference ?? p.ChequeNumber ?? '', amount: dec(p.Amount).neg() })),
    ...returns.flatMap((row) => row.payments.filter((p) => p.state === 'Posted' && p.MethodKind === 'OnCredit').map((p) => ({ id: p.id, at: p.PaidAt, date: p.BusinessDate, number: row.sale.Number, what: 'Return', reference: '', amount: dec(p.Amount).neg() }))),
  ]).sort((a, b) => cmp(a.date, b.date) || cmp(a.at, b.at) || cmp(a.number, b.number));
  const opening = sumOf(all.filter((row) => row.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((row) => row.date >= from && row.date <= to).map((row) => {
    balance = balance.add(row.amount);
    return { ...row, amount: stored(row.amount), balance: stored(balance) };
  });
  return { opening: stored(opening), rows, closing: stored(balance), capped: credits.capped };
}

/** Goods reserved and not yet released, with what was paid on them. */
export async function layaways(store) {
  const [open, customers] = await Promise.all([listAll(store, 'sale', { where: { Kind: 'Layaway' }, state: 'Open' }), listAll(store, 'customer')]);
  const named = byId(customers);
  const rows = await Promise.all(open.map(async (sale) => {
    const paid = positionOf(await loadSale(store, sale.id)).deposit;
    return { id: sale.id, number: sale.Number, date: sale.BusinessDate, pickUpBy: sale.PickUpBy ?? null, customer: sale.Customer, name: customerName(named.get(sale.Customer)), lines: sale.Basket.lines, total: sale.Basket.total, paid: stored(paid), left: stored(dec(sale.Basket.total).sub(paid)) };
  }));
  return { rows, totals: { total: stored(sumOf(rows, 'total')), paid: stored(sumOf(rows, 'paid')), left: stored(sumOf(rows, 'left')) }, capped: open.capped };
}

export async function parkedTickets(store) {
  const open = await listAll(store, 'sale', { where: { Kind: 'Sale' }, state: 'Open' });
  return { rows: open.map((sale) => ({ id: sale.id, number: sale.Number, label: sale.Label ?? '', date: sale.BusinessDate, at: sale.OpenedAt, lines: sale.Basket?.lines ?? [], discount: sale.Basket?.discount ?? null, total: sale.Basket?.total ?? 0 })), capped: open.capped };
}
