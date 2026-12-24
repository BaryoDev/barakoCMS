// What one customer owes on account, at the front desk and at the till together, so that one credit limit covers both.
import { ZERO, sumOf } from '../hotel/commands/common.mjs';
import { stayAccounts } from '../hotel/commands/accounts.mjs';
import { customerIds } from '../hotel/commands/customers.mjs';
import { openAccounts } from '../pos/commands/money.mjs';

/** Entries joined into this customer count too. A small package may have only one of the two. */
export async function owedOnAccount(store, customer) {
  const [stays, tickets] = await Promise.all([
    store.definition('booking') ? stayAccounts(store, { customer }) : [],
    store.definition('sale') ? customerIds(store, customer).then((ids) => Promise.all(ids.map((id) => openAccounts(store, { customer: id })))) : [],
  ]);
  return { owed: tickets.reduce((total, rows) => total.add(sumOf(rows, 'owed')), ZERO).add(sumOf(stays, 'owed')), capped: Boolean(stays.capped || tickets.some((rows) => rows.capped)) };
}
