// Reading the journal. Every report and the year end add up the same way, here. A journal only gets longer, so what it comes to at the end of a day
// starts from the balances kept nearest to it, and only the entries between are read.
import { dec } from '../../engine/decimal.mjs';
import { countOf, whole } from '../../engine/whole.mjs';
import { fromNearest, keepSum, mayKeep } from '../shared/kept.mjs';
import { addDays, isDay } from '../../shell/dates.mjs';

export const ZERO = dec(0);
export const amount = (value) => dec(value ?? 0);
export const money = (value) => value.round(2).toNumber();
export const total = (values) => values.reduce((sum, value) => sum.add(amount(value)), ZERO);
export const monthOf = (date) => date.slice(0, 7);

/** The accounts by code. */
export async function accountsOf(store) {
  return new Map((await store.list('account')).map((entry) => [entry.data.Code, entry.data]).sort(([a], [b]) => compare(a, b)));
}

/** The journal entries from one day to another, both included, in the order of their date. */
export async function entriesOf(store, { from, to } = {}) {
  const entries = await whole(store, 'journal', { where: from || to ? { BusinessDate: { ...(from && { gte: from }), ...(to && { lte: to }) } } : {} });
  return entries.sort((a, b) => compare(a.data.BusinessDate, b.data.BusinessDate) || compare(a.data.Number ?? '', b.data.Number ?? ''));
}

export async function loadLedger(store, days) {
  const [accounts, entries] = await Promise.all([accountsOf(store), entriesOf(store, days)]);
  return { accounts, entries };
}

const KEPT = 'journal';
const ALL = '9999-12-31';
/** The journal only takes entries and never changes one, so their number says whether any was added up to that day. */
const countsUntil = (store) => async (until) => ({ entries: await countOf(store, 'journal', { BusinessDate: { lte: until } }) });
const keyOf = (fund, account) => JSON.stringify([fund, account]);

/** What the journal comes to: sums by fund and account, the number of entries of each month, and the entries whose date is no day. */
const nothing = () => ({ sums: new Map(), months: new Map(), wrong: [] });

function put(state, entries, sign) {
  for (const [key, sum] of sumLines(linesOf(entries), ({ line }) => keyOf(line.Fund ?? '', line.Account))) {
    const held = state.sums.get(key) ?? { debit: ZERO, credit: ZERO };
    const now = { debit: held.debit.add(sum.debit.mul(sign)), credit: held.credit.add(sum.credit.mul(sign)) };
    if (sign < 0 && now.debit.isZero() && now.credit.isZero()) state.sums.delete(key);
    else state.sums.set(key, now);
  }
  for (const { data } of entries) state.months.set(data.Period, (state.months.get(data.Period) ?? 0) + sign);
  for (const [period, count] of state.months) if (count === 0) state.months.delete(period);
  if (sign > 0) state.wrong = withoutDay([...state.wrong, ...entries]);
}

const asRows = ({ sums, months, wrong }) => [
  ...[...sums].map(([key, { debit, credit }]) => ({ Sum: JSON.parse(key), Debit: money(debit), Credit: money(credit) })),
  ...[...months].map(([Period, Entries]) => ({ Period, Entries })),
  ...wrong.map(({ id, data: { Lines, ...data } }) => ({ Wrong: { id, data } })),
];

function fromRows(rows) {
  const state = nothing();
  for (const row of rows) {
    if (row.Sum) state.sums.set(keyOf(...row.Sum), { debit: amount(row.Debit), credit: amount(row.Credit) });
    else if (row.Period) state.months.set(row.Period, row.Entries);
    else state.wrong.push(row.Wrong);
  }
  return state;
}

/** The journal at the end of a day, with `wrong`, the entries of days that do not exist, only right with { before: true }. */
const journalAt = (store, date = ALL, options = {}) => fromNearest(store, KEPT, date, countsUntil(store), async (kept) => {
  const state = kept ? fromRows(kept.rows) : nothing();
  if (kept?.until === date) return state;
  const isLater = kept && kept.until > date;
  const [older, newer] = isLater ? [date, kept.until] : [kept?.until, date];
  const between = await whole(store, 'journal', { where: { BusinessDate: { ...(older && { gt: older }), lte: newer } } });
  put(state, between, isLater ? -1 : 1);
  return state;
}, options);

/** Debits and credits of each fund and account up to the end of a day: Map of JSON [fund, account] to { debit, credit }. */
export const fundsAt = async (store, date) => (await journalAt(store, date)).sums;

/** Debits and credits of each account up to the end of a day, both exact: Map of account to { debit, credit }. */
export async function balancesAt(store, date) {
  const sums = new Map();
  for (const [key, { debit, credit }] of await fundsAt(store, date)) {
    const [, account] = JSON.parse(key);
    const held = sums.get(account) ?? { debit: ZERO, credit: ZERO };
    sums.set(account, { debit: held.debit.add(debit), credit: held.credit.add(credit) });
  }
  return sums;
}

/** The whole journal in short: the months it has entries in, with how many, and the entries with a wrong date that nobody took back. */
export async function journalMonths(store) {
  const { months, wrong } = await journalAt(store, ALL, { before: true });
  return { months, wrong };
}

/** Keeps what the journal came to at the end of a day, unless that is done. True when it was kept now. */
export async function keepJournal(store, ctx, until) {
  if (!mayKeep(store) || !store.can('read', 'journal')) return false;
  return keepSum(store, ctx, { of: KEPT, until, countsNow: countsUntil(store), read: async () => asRows(await journalAt(store, until, { before: true })) });
}

/** The entries of days that do not exist and were not taken back. An earlier edition took any two digits as a month or a day. */
export function withoutDay(entries) {
  const reversed = new Set(entries.map(({ data }) => data.Reverses));
  return entries.filter(({ id, data }) => !isDay(data.BusinessDate) && !data.Reverses && !reversed.has(id));
}

export const compare = (a, b) => (a < b ? -1 : a > b ? 1 : 0);

/** The lines of the entries that fit: { from, to, account, project, fund, party, origin, skipClosing }. */
export function* linesOf(entries, { from, to, account, project, fund, party, origin, skipClosing } = {}) {
  for (const entry of entries) {
    const { BusinessDate, Origin, Lines } = entry.data;
    if ((from && BusinessDate < from) || (to && BusinessDate > to)) continue;
    if ((origin && Origin !== origin) || (skipClosing && Origin === 'Closing')) continue;
    for (const line of Lines) {
      if (account && line.Account !== account) continue;
      if (project && line.Project !== project) continue;
      if (fund !== undefined && (line.Fund ?? '') !== fund) continue;
      if (party && line.Party !== party) continue;
      yield { entry, line, debit: amount(line.Debit), credit: amount(line.Credit) };
    }
  }
}

/** Debits less credits by a key of the line, by account when none is given. */
export function sumLines(lines, keyOf = ({ line }) => line.Account) {
  const sums = new Map();
  for (const item of lines) {
    const key = keyOf(item);
    const held = sums.get(key) ?? { debit: ZERO, credit: ZERO };
    sums.set(key, { debit: held.debit.add(item.debit), credit: held.credit.add(item.credit) });
  }
  return sums;
}

export const net = ({ debit, credit } = { debit: ZERO, credit: ZERO }) => debit.sub(credit);
export const isIncomeOrExpense = (account) => account?.Kind === 'Income' || account?.Kind === 'Expense';

export const dayBefore = (date) => addDays(date, -1);
