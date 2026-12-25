// What customers owe the whole business, gathered from the parts it uses. Every screen and paper that says what somebody owes asks here.
// Every part keeps its own accounts and takes its own money. Here they are only put side by side, so nothing is counted twice.
import { whole } from '../../engine/whole.mjs';
import { ZERO, dec } from '../hotel/commands/common.mjs';
import { customerIds } from '../hotel/commands/customers.mjs';
import { ageOf, agesOf } from '../inventory/ages.mjs';
import { NOT_FOUND, namedBy } from '../inventory/commands/common.mjs';
import { compare } from '../books/ledger.mjs';
import { customerNames } from './customer-names.mjs';

const LAST_DAY = '9999-12-31';
const total = (rows, field) => rows.reduce((sum, row) => sum.add(dec(row[field] ?? 0)), ZERO);
const nameOf = (customer) => customerNames(customer) || 'No name';

/** What is unpaid is made of bills, each with the day it is due. A payment always goes to the oldest bill. */
function unpaidBills(bills, paid) {
  let left = dec(paid);
  return bills.flatMap(({ due, amount }) => {
    const used = left.min(dec(amount));
    left = left.sub(used);
    const owed = dec(amount).sub(used);
    return owed.isZero() ? [] : [{ due, owed }];
  });
}

const hotel = {
  part: 'hotel', title: 'Hotel', reads: ['booking', 'payment'], takes: 'payment', drawer: true,
  async open(store, { date, id }) {
    const { stayAccounts } = await import('../hotel/commands/accounts.mjs');
    const stays = await stayAccounts(store, { date, customer: id });
    return stays.map(({ booking, payments, due, date: from, owed }) => {
      const paid = total(payments.filter((p) => p.Kind === 'OnAccount'), 'Amount');
      return { customer: booking.Customer, id: booking.id, number: booking.Number, what: `Stay of ${booking.GuestName}`, date: from, due, charged: owed.add(paid), paid, owed, bills: [{ due, owed }], go: ['hotel-bill', { id: booking.id }] };
    });
  },
  async statement(store, { customer, to }, ctx) {
    const { customerStatement } = await import('../hotel/reports/accounts.mjs');
    const { rows } = await customerStatement(store, { customer, to }, ctx);
    const what = { Stay: 'Stay, charged to account', Payment: 'Received on account', 'Taken off': 'Taken off the account' };
    return rows.map((row) => ({ ...row, what: what[row.what], detail: [row.what === 'Stay' && row.guest, row.reference].filter(Boolean).join(', '), go: ['hotel-bill', { id: row.booking }] }));
  },
  async collect(store, { items: [item], ...payment }, ctx) {
    const { collectAccount } = await import('../hotel/commands/payments.mjs');
    return collectAccount(store, { ...payment, customer: item.customer, booking: item.id }, ctx);
  },
};

const till = {
  part: 'pos', title: 'Till', reads: ['sale', 'payment'], takes: 'payment', drawer: true,
  async open(store, { date, ids }, ctx) {
    const { receivables } = await import('../pos/reports/accounts.mjs');
    const found = await Promise.all((ids ?? [undefined]).map((customer) => receivables(store, { date, customer }, ctx)));
    return found.flatMap(({ rows }) => rows).flatMap(({ customer, sales }) => sales.map(({ id, number, date: day, due, goods, paid, owed }) => ({ customer, id, number: number ?? 'Not sent yet', what: 'Goods on account', date: day, due: due ?? day, charged: dec(goods), paid: dec(paid), owed: dec(owed), bills: [{ due, owed }], go: ['pos-sale', { id }] })));
  },
  async statement(store, { ids, to }) {
    const { customerStatement } = await import('../pos/reports/accounts.mjs');
    const found = await Promise.all(ids.map((customer) => customerStatement(store, { customer, to })));
    const what = { Sale: 'Goods, charged to account', Payment: 'Received on account', Return: 'Goods returned' };
    return found.flatMap(({ rows }) => rows.map((row) => ({ ...row, what: what[row.what], detail: row.reference })));
  },
  together: true,
  async collect(store, { items, ...payment }, ctx) {
    const { collect } = await import('../pos/commands/after-sale.mjs');
    return collect(store, { ...payment, sales: items.map(({ id }) => id), customer: items[0].customer }, ctx);
  },
};

const ENTRY = { Advance: 'Advance billed', Progress: 'Work billed', Release: 'Retention billed', Collection: 'Payment', Cancel: 'Cancelled' };

/** All projects, or those of these customers and this one: { ids, project }. */
const projectsOf = async (store, { ids, project }) => (await whole(store, 'project')).filter(({ id, data }) => (!ids && !project) || id === project || Boolean(ids?.includes(data.Customer)));

const projects = {
  part: 'construction', title: 'Projects', reads: ['project', 'projectEntry'], takes: 'projectEntry',
  async open(store, { date, ...only }) {
    const [{ entriesOf, standing }, list] = await Promise.all([import('../construction/position.mjs'), projectsOf(store, only)]);
    const entries = only.ids || only.project ? (await Promise.all(list.map(({ id }) => entriesOf(store, id)))).flat() : await entriesOf(store);
    return list.map(({ id, data }) => {
      const kept = standing(entries.filter((entry) => entry.data.Project === id && entry.data.BusinessDate <= date)).map((entry) => entry.data);
      const billed = kept.filter((entry) => dec(entry.NetBilled ?? 0).cmp(ZERO) > 0).map((entry) => ({ due: entry.BusinessDate, amount: entry.NetBilled }));
      const paid = total(kept, 'Collected').add(total(kept, 'Withheld'));
      const charged = total(billed, 'amount');
      const bills = unpaidBills(billed, paid);
      return { customer: data.Customer, client: data.ClientName || data.Name, id, number: data.Number ?? '', what: data.Name, date: bills[0]?.due ?? billed[0]?.due ?? '', due: bills[0]?.due ?? '', charged, paid, owed: charged.sub(paid), bills, go: ['construction-project', { id, tab: 'billings' }] };
    });
  },
  async statement(store, { ids, project, to }) {
    const { entriesOf } = await import('../construction/position.mjs');
    const mine = await projectsOf(store, { ids, project });
    const found = await Promise.all(mine.map(async ({ id, data }) => (await entriesOf(store, id)).filter((entry) => entry.data.BusinessDate <= to && !dec(entry.data.Receivable ?? 0).isZero()).map((entry) => ({
      id: entry.id, at: entry.createdAt ?? '', date: entry.data.BusinessDate, number: entry.data.Number ?? '', what: ENTRY[entry.data.Kind] ?? entry.data.Kind, detail: [data.Name, entry.data.Reference].filter(Boolean).join(', '), amount: entry.data.Receivable, go: ['construction-project', { id, tab: 'billings' }],
    }))));
    return found.flat();
  },
  async collect(store, { items: [item], method, amount, reference, chequeNumber }, ctx) {
    const { collect } = await import('../construction/commands/billing.mjs');
    const kind = (store.definition('payMethod') ? (await store.list('payMethod')).find(({ id }) => id === method)?.data.Kind : null) ?? method;
    return collect(store, { project: item.id, amount, method: kind, reference: reference || chequeNumber }, ctx);
  },
};

const usedBy = (store, { tenant }) => [hotel, till, projects].filter(({ part, reads }) => store.definition(reads[0]) && (!tenant?.parts || tenant.parts.includes(part)));
const mayRead = (store) => ({ reads }) => reads.every((type) => store.can('read', type));

/** Whether the business uses a part: 'hotel', 'pos' or 'construction'. */
export const usesPart = (store, ctx, part) => usedBy(store, ctx).some((source) => source.part === part);

/** The parts this person sees, and the titles of those they may not see, which the page must then say. */
export function partsOf(store, ctx) {
  const used = usedBy(store, ctx);
  return { parts: used.filter(mayRead(store)), hidden: used.filter((source) => !mayRead(store)(source)).map(({ title }) => title) };
}

/** Who stands now for each of these customers: a map of their id to the entry, as { id, state, ... }. Somebody who was merged is followed. */
async function currentOf(store, ids) {
  const found = new Map();
  let next = [...new Set(ids)].filter(Boolean);
  for (let hops = 0; next.length > 0 && hops < 20; hops++) {
    for (const [id, entry] of await namedBy(store, 'customer', next)) found.set(id, entry);
    next = [...new Set([...found.values()].filter((entry) => entry.state === 'Merged').map((entry) => entry.MergedInto))].filter((id) => id && !found.has(id));
  }
  const follow = (id) => {
    let entry = found.get(id);
    for (let hops = 0; entry?.state === 'Merged' && hops < 20; hops++) entry = found.get(entry.MergedInto);
    return entry;
  };
  return new Map(ids.map((id) => [id, follow(id)]));
}

const projectIn = (id) => (id.startsWith('project-') ? id.slice('project-'.length) : null);
const accountOf = (customer) => ({ id: customer.id, name: nameOf(customer), phone: customer.Phone ?? '', address: customer.Address ?? '', limit: customer.CreditLimit ?? null, items: [] });

const later = (a, b) => compare(a.due || LAST_DAY, b.due || LAST_DAY) || compare(a.number, b.number);

async function itemsOf(store, options, ctx, parts) {
  const found = await Promise.all(parts.map(async (source) => (await source.open(store, options, ctx)).map((row) => ({ ...row, part: source.part, from: source.title, key: `${source.part}-${row.id}` }))));
  return found.flat().filter((row) => !row.owed.isZero());
}

/**
 * Every account with something open at the end of a day: { date }, and with { all: true } every other customer too. Each has `items`, the stays, sales and
 * projects still open, oldest first. Charged and paid are of those only; the statement has everything.
 */
export async function owedAccounts(store, { date, all = false }, ctx) {
  const { parts, hidden } = partsOf(store, ctx);
  const items = await itemsOf(store, { date }, ctx, parts);
  const [customers, everybody] = await Promise.all([currentOf(store, items.map((row) => row.customer).filter(Boolean)), all ? whole(store, 'customer') : []]);
  const accounts = new Map(everybody.filter((entry) => entry.state !== 'Merged').map(({ id, data }) => [id, accountOf({ id, ...data })]));
  for (const row of items) {
    // A project can have a client who is not on the list of customers.
    const id = row.customer ? customers.get(row.customer)?.id ?? row.customer : `project-${row.id}`;
    if (!accounts.has(id)) accounts.set(id, accountOf(customers.get(row.customer) ?? { id, LastName: row.client || (row.customer && NOT_FOUND) }));
    accounts.get(id).items.push(row);
  }
  const rows = [...accounts.values()].map((account) => withTotals(account, date));
  return { date, rows: rows.sort((a, b) => a.name.localeCompare(b.name)), totals: totalsOf(rows), hidden };
}

const aged = (items, date) => agesOf(items.flatMap(({ bills }) => bills).map(({ due, owed }) => ({ age: ageOf(due, date), amount: dec(owed) })));

function withTotals(account, date) {
  const items = [...account.items].sort(later);
  const { total: owed, ...ages } = aged(items, date);
  const late = dec(owed).sub(dec(ages.notDue));
  // What a project is billed goes by its contract, and only what is bought on account counts against the limit.
  const left = account.limit === null ? null : dec(account.limit).sub(total(items.filter(({ part }) => part !== 'construction'), 'owed')).toNumber();
  return { ...account, left, items, ...ages, owed, late: late.toNumber(), charged: total(items, 'charged').toNumber(), paid: total(items, 'paid').toNumber(), due: items.find((item) => item.due)?.due ?? '', parts: [...new Set(items.map(({ from }) => from))].join(', ') };
}

const SUMS = ['owed', 'late', 'charged', 'paid', 'notDue', 'days30', 'days60', 'days90', 'over90'];
const totalsOf = (rows) => Object.fromEntries(SUMS.map((field) => [field, total(rows, field).toNumber()]));

/** One account at the end of a day: { id, date }. `account` is null for somebody who is not on the list, or is there under another entry. */
export async function owedAccount(store, { id, date }, ctx) {
  const { parts, hidden } = partsOf(store, ctx);
  const project = projectIn(id);
  if (project) {
    const items = await itemsOf(store, { date, project }, ctx, parts.filter(({ part }) => part === 'construction'));
    return { account: items.length > 0 ? withTotals({ ...accountOf({ id, LastName: items[0].client }), items }, date) : null, hidden };
  }
  const customer = await store.get(id);
  if (!customer || customer.state === 'Merged') return { account: null, hidden };
  const items = await itemsOf(store, { date, id, ids: await customerIds(store, id) }, ctx, parts);
  return { account: withTotals({ ...accountOf({ id, ...customer.data }), items }, date), hidden };
}

/** Everything charged to one customer and paid by them, from every part, with the balance after each: { id, from, to }. */
export async function accountStatement(store, { id, from, to }, ctx) {
  const project = projectIn(id);
  const ids = project ? [] : await customerIds(store, id);
  const { parts } = partsOf(store, ctx);
  const found = await Promise.all(parts.filter(({ part }) => !project || part === 'construction').map((source) => source.statement(store, { customer: id, ids, project, to }, ctx)));
  const all = found.flat().sort((a, b) => compare(a.date, b.date) || compare(a.at ?? '', b.at ?? '') || compare(a.number ?? '', b.number ?? ''));
  const opening = total(all.filter((row) => row.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((row) => row.date >= from).map((row) => {
    const amount = dec(row.amount);
    balance = balance.add(amount);
    const isCharge = amount.cmp(ZERO) > 0;
    return { ...row, charge: isCharge ? amount.toNumber() : null, payment: isCharge ? null : amount.neg().toNumber(), balance: balance.toNumber() };
  });
  return { opening: opening.toNumber(), rows, closing: balance.toNumber() };
}
