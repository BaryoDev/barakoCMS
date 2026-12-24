// What customers owe for stays that were charged to an account. The rows have the same shape as those of the till, so both can go on one list.
import { ageOf, agesOf } from '../../inventory/ages.mjs';
import { ZERO, cmp, dayFrom, dec, stored, today } from '../commands/common.mjs';
import { stayAccounts } from '../commands/accounts.mjs';
import { currentCustomer, nameOf } from '../commands/customers.mjs';
import { groupBy } from './reading.mjs';

const agesAt = (accounts, date) => agesOf(accounts.map((row) => ({ age: ageOf(row.due, date), amount: row.owed })));

/** Everyone who owes something at the end of a day, with how long it has been due: { date }. */
export async function customerAccounts(store, { date: asked } = {}, ctx) {
  const date = dayFrom(asked ?? (ctx && today(ctx)), 'date', 'report');
  const accounts = await stayAccounts(store, { date });
  const open = accounts.filter((row) => !row.owed.isZero());
  const customers = await Promise.all(open.map((row) => currentCustomer(store, row.booking.Customer)));
  const known = new Map(customers.map((c) => [c.id, c]));
  const rows = [...groupBy(open.map((row, i) => ({ ...row, customer: customers[i].id })), 'customer')].map(([id, list]) => ({
    customer: id, name: nameOf(known.get(id)), phone: known.get(id).Phone ?? '', creditLimit: known.get(id).CreditLimit ?? null, ...agesAt(list, date),
    stays: list.map((row) => ({ id: row.booking.id, number: row.booking.Number, date: row.date, due: row.due, owed: stored(row.owed), age: ageOf(row.due, date) })),
  }));
  return { date, rows: rows.sort((a, b) => cmp(a.name, b.name)), totals: agesAt(open, date), capped: accounts.capped };
}

const WHAT = { Payment: 'Stay', Refund: 'Taken off', OnAccount: 'Payment' };

/** Charges on account, payments and the balance after each: { customer, from, to }. What was owed before `from` is in `opening`. */
export async function customerStatement(store, { customer: id, from = '0000-01-01', to } = {}, ctx) {
  const customer = await currentCustomer(store, id);
  const until = to ?? (ctx ? today(ctx) : '9999-12-31');
  const accounts = await stayAccounts(store, { customer: customer.id, date: until });
  const all = accounts.flatMap(({ booking, due, payments }) => payments.map((p) => ({
    id: p.id, at: p.PaidAt, date: p.BusinessDate, what: WHAT[p.Kind], booking: booking.id, number: p.Kind === 'Payment' ? booking.Number : p.Number, guest: booking.GuestName, due: p.Kind === 'Payment' ? due : null,
    reference: p.Reference ?? p.ChequeNumber ?? '', amount: p.Kind === 'Payment' ? dec(p.Amount) : dec(p.Amount).neg(),
  }))).sort((a, b) => cmp(a.date, b.date) || cmp(a.at, b.at) || cmp(a.number ?? '', b.number ?? ''));
  let balance = all.filter((row) => row.date < from).reduce((sum, row) => sum.add(row.amount), ZERO);
  const opening = stored(balance);
  const rows = all.filter((row) => row.date >= from).map((row) => {
    balance = balance.add(row.amount);
    return { ...row, amount: stored(row.amount), charge: row.amount.cmp(0) > 0 ? stored(row.amount) : 0, payment: row.amount.cmp(0) < 0 ? stored(row.amount.neg()) : 0, balance: stored(balance) };
  });
  return { customer, name: nameOf(customer), from, to: until, opening, rows, closing: stored(balance), ages: agesAt(accounts, until), capped: accounts.capped };
}
