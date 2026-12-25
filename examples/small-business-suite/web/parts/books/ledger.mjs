// Reading the journal. Every report and the year end add up the same way, here.
import { dec } from '../../engine/decimal.mjs';
import { addDays, isDay } from '../../shell/dates.mjs';

export const ZERO = dec(0);
export const amount = (value) => dec(value ?? 0);
export const money = (value) => value.round(2).toNumber();
export const total = (values) => values.reduce((sum, value) => sum.add(amount(value)), ZERO);
export const monthOf = (date) => date.slice(0, 7);

/** The accounts by code and every journal entry in the order of its date. */
export async function loadLedger(store) {
  const [accounts, entries] = await Promise.all([store.list('account'), store.list('journal')]);
  const byCode = new Map(accounts.map((entry) => [entry.data.Code, entry.data]).sort(([a], [b]) => compare(a, b)));
  entries.sort((a, b) => compare(a.data.BusinessDate, b.data.BusinessDate) || compare(a.data.Number ?? '', b.data.Number ?? ''));
  return { accounts: byCode, entries, capped: Boolean(accounts.capped || entries.capped) };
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
