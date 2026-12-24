// What customers owe the whole business, gathered from the parts it uses, and one payment shared out over what they owe.
// Every part keeps its own accounts and takes its own money. Here they are only put side by side, so nothing is counted twice.
import { CommandError } from '../../../engine/errors.mjs';
import { dec } from '../../../shell/kit.mjs';
import { ageOf, agesOf } from '../../inventory/ages.mjs';
import { onDrawer } from '../../shared/turns.mjs';
import { compare } from '../ledger.mjs';
import { typed } from './common.mjs';

const ZERO = dec(0);
const STEP_LIMIT = 100;
const LAST_DAY = '9999-12-31';
const total = (rows, field) => rows.reduce((sum, row) => sum.add(dec(row[field] ?? 0)), ZERO);
const nameOf = (customer) => customer?.Company || [customer?.FirstName, customer?.LastName].filter(Boolean).join(' ') || 'No name';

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
  async open(store, { date }) {
    const { stayAccounts } = await import('../../hotel/commands/accounts.mjs');
    const stays = await stayAccounts(store, { date });
    const rows = stays.map(({ booking, payments, due, date: from, owed }) => {
      const paid = total(payments.filter((p) => p.Kind === 'OnAccount'), 'Amount');
      return { customer: booking.Customer, id: booking.id, number: booking.Number, what: `Stay of ${booking.GuestName}`, date: from, due, charged: owed.add(paid), paid, owed, bills: [{ due, owed }], go: ['hotel-bill', { id: booking.id }] };
    });
    return { rows, capped: stays.capped };
  },
  async statement(store, { customer, to }, ctx) {
    const { customerStatement } = await import('../../hotel/reports/accounts.mjs');
    const { rows, capped } = await customerStatement(store, { customer, to }, ctx);
    const what = { Stay: 'Stay', Payment: 'Payment', 'Taken off': 'Taken off the bill' };
    return { rows: rows.map((row) => ({ ...row, what: what[row.what], detail: [row.what === 'Stay' && row.guest, row.reference].filter(Boolean).join(', '), go: ['hotel-bill', { id: row.booking }] })), capped };
  },
  async collect(store, { item, ...payment }, ctx) {
    const { collectAccount } = await import('../../hotel/commands/payments.mjs');
    return collectAccount(store, { ...payment, customer: item.customer, booking: item.id }, ctx);
  },
};

const till = {
  part: 'pos', title: 'Till', reads: ['sale', 'payment'], takes: 'payment', drawer: true,
  async open(store, { date }, ctx) {
    const { receivables } = await import('../../pos/reports/accounts.mjs');
    const { rows, capped } = await receivables(store, { date }, ctx);
    return {
      capped,
      rows: rows.flatMap(({ customer, sales }) => sales.map(({ id, number, date: day, due, goods, paid, owed }) => ({ customer, id, number: number ?? 'Not sent yet', what: 'Goods on account', date: day, due: due ?? day, charged: dec(goods), paid: dec(paid), owed: dec(owed), bills: [{ due, owed }], go: ['pos-sale', { id }] }))),
    };
  },
  async statement(store, { ids, to }) {
    const { customerStatement } = await import('../../pos/reports/accounts.mjs');
    const found = await Promise.all(ids.map((customer) => customerStatement(store, { customer, to })));
    const what = { Sale: 'Goods on account', Payment: 'Payment', Return: 'Goods returned' };
    return { rows: found.flatMap(({ rows }) => rows.map((row) => ({ ...row, what: what[row.what], detail: row.reference }))), capped: found.some((one) => one.capped) };
  },
  async collect(store, { item, ...payment }, ctx) {
    const { collect } = await import('../../pos/commands/after-sale.mjs');
    return collect(store, { ...payment, sale: item.id, customer: item.customer }, ctx);
  },
};

const ENTRY = { Advance: 'Advance billed', Progress: 'Work billed', Release: 'Retention billed', Collection: 'Payment', Cancel: 'Cancelled' };

const projects = {
  part: 'construction', title: 'Projects', reads: ['project', 'projectEntry'], takes: 'projectEntry',
  async open(store, { date }) {
    const [{ entriesOf, standing }, list] = await Promise.all([import('../../construction/position.mjs'), store.list('project')]);
    const entries = await entriesOf(store);
    const rows = list.map(({ id, data }) => {
      const kept = standing(entries.filter((entry) => entry.data.Project === id && entry.data.BusinessDate <= date)).map((entry) => entry.data);
      const billed = kept.filter((entry) => dec(entry.NetBilled ?? 0).cmp(ZERO) > 0).map((entry) => ({ due: entry.BusinessDate, amount: entry.NetBilled }));
      const paid = total(kept, 'Collected').add(total(kept, 'Withheld'));
      const charged = total(billed, 'amount');
      const bills = unpaidBills(billed, paid);
      return { customer: data.Customer, client: data.ClientName || data.Name, id, number: data.Number ?? '', what: data.Name, date: bills[0]?.due ?? billed[0]?.due ?? '', due: bills[0]?.due ?? '', charged, paid, owed: charged.sub(paid), bills, go: ['construction-project', { id, tab: 'billings' }] };
    });
    return { rows, capped: Boolean(list.capped) || entries.incomplete };
  },
  async statement(store, { ids, project, to }) {
    const { entriesOf } = await import('../../construction/position.mjs');
    const mine = (await store.list('project')).filter(({ id, data }) => id === project || ids.includes(data.Customer));
    const found = await Promise.all(mine.map(async ({ id, data }) => (await entriesOf(store, id)).filter((entry) => entry.data.BusinessDate <= to && !dec(entry.data.Receivable ?? 0).isZero()).map((entry) => ({
      id: entry.id, at: entry.createdAt ?? '', date: entry.data.BusinessDate, number: entry.data.Number ?? '', what: ENTRY[entry.data.Kind] ?? entry.data.Kind, detail: [data.Name, entry.data.Reference].filter(Boolean).join(', '), amount: entry.data.Receivable, go: ['construction-project', { id, tab: 'billings' }],
    }))));
    return { rows: found.flat(), capped: false };
  },
  async collect(store, { item, method, amount, reference, chequeNumber }, ctx) {
    const { collect } = await import('../../construction/commands/billing.mjs');
    const kind = (store.definition('payMethod') ? (await store.list('payMethod')).find(({ id }) => id === method)?.data.Kind : null) ?? method;
    return collect(store, { project: item.id, amount, method: kind, reference: reference || chequeNumber }, ctx);
  },
};

const usedBy = (store, { tenant }) => [hotel, till, projects].filter(({ part, reads }) => store.definition(reads[0]) && (!tenant?.parts || tenant.parts.includes(part)));
const mayRead = (store) => ({ reads }) => reads.every((type) => store.can('read', type));

/** The parts this person sees, and the titles of those they may not see, which the page must then say. */
export function partsOf(store, ctx) {
  const used = usedBy(store, ctx);
  return { parts: used.filter(mayRead(store)), hidden: used.filter((source) => !mayRead(store)(source)).map(({ title }) => title) };
}

/** Follows every customer who was merged into another. */
async function customersOf(store) {
  const entries = new Map((await store.list('customer')).map((entry) => [entry.id, entry]));
  const standsFor = (id) => {
    let found = entries.get(id);
    for (let hops = 0; found?.state === 'Merged' && hops < 20; hops++) found = entries.get(found.data.MergedInto);
    return found?.id ?? id;
  };
  return { entries, standsFor };
}

const later = (a, b) => compare(a.due || LAST_DAY, b.due || LAST_DAY) || compare(a.number, b.number);

/** Every account at the end of a day: { date }. Each has `items`, the stays, sales and projects still open, oldest first. Charged and paid are of those only; the statement has everything. */
export async function owedAccounts(store, { date }, ctx) {
  const { parts, hidden } = partsOf(store, ctx);
  const [{ entries, standsFor }, ...found] = await Promise.all([customersOf(store), ...parts.map(async (source) => ({ source, ...(await source.open(store, { date }, ctx)) }))]);
  const accounts = new Map([...entries.values()].filter((entry) => entry.state !== 'Merged').map(({ id, data }) => [id, { id, name: nameOf(data), phone: data.Phone ?? '', address: data.Address ?? '', limit: data.CreditLimit ?? null, items: [] }]));
  for (const { source, rows } of found) {
    for (const row of rows.filter((one) => !one.owed.isZero())) {
      // A project can have a client who is not on the list of customers.
      const id = row.customer ? standsFor(row.customer) : `project-${row.id}`;
      if (!accounts.has(id)) accounts.set(id, { id, name: row.client ?? 'No name', phone: '', address: '', limit: null, items: [] });
      accounts.get(id).items.push({ ...row, part: source.part, from: source.title, key: `${source.part}-${row.id}` });
    }
  }
  const rows = [...accounts.values()].map((account) => withTotals(account, date));
  return { date, rows: rows.sort((a, b) => a.name.localeCompare(b.name)), totals: totalsOf(rows), hidden, capped: found.some((one) => one.capped) };
}

const aged = (items, date) => agesOf(items.flatMap(({ bills }) => bills).map(({ due, owed }) => ({ age: ageOf(due, date), amount: dec(owed) })));

function withTotals(account, date) {
  const items = [...account.items].sort(later);
  const { total: owed, ...ages } = aged(items, date);
  const late = dec(owed).sub(dec(ages.notDue));
  return { ...account, items, ...ages, owed, late: late.toNumber(), charged: total(items, 'charged').toNumber(), paid: total(items, 'paid').toNumber(), due: items.find((item) => item.due)?.due ?? '', parts: [...new Set(items.map(({ from }) => from))].join(', ') };
}

const SUMS = ['owed', 'late', 'charged', 'paid', 'notDue', 'days30', 'days60', 'days90', 'over90'];
const totalsOf = (rows) => Object.fromEntries(SUMS.map((field) => [field, total(rows, field).toNumber()]));

export async function owedAccount(store, { id, date }, ctx) {
  const { rows, hidden, capped } = await owedAccounts(store, { date }, ctx);
  return { account: rows.find((row) => row.id === id) ?? null, hidden, capped };
}

/** Everything charged to one customer and paid by them, from every part, with the balance after each: { id, from, to }. */
export async function accountStatement(store, { id, from, to }, ctx) {
  const { entries, standsFor } = await customersOf(store);
  const ids = [...entries.keys()].filter((one) => standsFor(one) === id);
  const project = id.startsWith('project-') ? id.slice('project-'.length) : null;
  const { parts } = partsOf(store, ctx);
  const found = await Promise.all(parts.filter(({ part }) => !project || part === 'construction').map((source) => source.statement(store, { customer: id, ids, project, to }, ctx)));
  const all = found.flatMap(({ rows }) => rows).sort((a, b) => compare(a.date, b.date) || compare(a.at ?? '', b.at ?? '') || compare(a.number ?? '', b.number ?? ''));
  const opening = total(all.filter((row) => row.date < from), 'amount');
  let balance = opening;
  const rows = all.filter((row) => row.date >= from).map((row) => {
    const amount = dec(row.amount);
    balance = balance.add(amount);
    const isCharge = amount.cmp(ZERO) > 0;
    return { ...row, charge: isCharge ? amount.toNumber() : null, payment: isCharge ? null : amount.neg().toNumber(), balance: balance.toNumber() };
  });
  return { opening: opening.toNumber(), rows, closing: balance.toNumber(), capped: found.some((one) => one.capped) };
}

/** How an amount is shared out, oldest first, over the chosen items: [{ item, amount }]. What is more than all of them stays in `over`. */
export function shareOut(items, amount) {
  let left = dec(amount);
  const shares = items.map((item) => {
    const part = left.min(item.owed);
    left = left.sub(part);
    return { item, amount: part };
  });
  return { shares, over: left };
}

/** The items a payment can go to. */
export const payable = (account) => account.items.filter((item) => item.owed.cmp(ZERO) > 0);

/** collectOwed({ customer, amount, method, tendered, reference, bank, chequeNumber, note, only: [item keys] }): one payment in one step, whatever parts it pays for. */
async function collectShares(store, { customer, only, tendered, ...payment }, ctx) {
  const refuse = (message, field) => { throw new CommandError(message, { field }); };
  const { account } = await owedAccount(store, { id: customer, date: LAST_DAY }, ctx);
  const items = account ? payable(account).filter((item) => !only || only.includes(item.key)) : [];
  if (items.length === 0) refuse('Nothing is owed on what you chose.', 'amount');
  const amount = typed(payment.amount);
  if (amount.cmp(ZERO) <= 0) refuse('The amount must be above zero.', 'amount');
  const { shares, over } = shareOut(items, amount);
  if (!over.isZero()) refuse(`Only ${total(items, 'owed').toFixed(2)} is owed on what you chose.`, 'amount');
  const { parts } = partsOf(store, ctx);
  const paid = shares.filter((share) => !share.amount.isZero());
  // The cash handed over goes with the last payment into the drawer, which then also gives the change.
  const last = paid.findLast(({ item }) => parts.find(({ part }) => part === item.part).drawer);
  const change = tendered ? typed(tendered).sub(amount) : ZERO;
  if (change.cmp(ZERO) < 0) refuse('This is less than the amount to pay.', 'tendered');
  const steps = [];
  for (const share of paid) {
    const source = parts.find(({ part }) => part === share.item.part);
    const given = tendered && share === last ? { tendered: share.amount.add(change).toFixed(2) } : {};
    const made = await source.collect(store, { ...payment, ...given, item: share.item, amount: share.amount.toFixed(2) }, ctx);
    steps.push(...made.steps);
  }
  if (steps.length > STEP_LIMIT) refuse('This pays too many things at once. Choose fewer of them.', 'amount');
  const left = dec(account.owed).sub(amount);
  return { steps, key: ctx.id(), result: { amount: amount.toNumber(), change: change.toNumber(), left: left.toNumber(), paid: paid.map(({ item }) => item.number) } };
}

export const collectOwed = onDrawer(collectShares);
