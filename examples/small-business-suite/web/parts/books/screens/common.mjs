import { useCallback, useLoad, useMemo, useState, dec, parseMoney, showDate } from '../../../shell/kit.mjs';
import { usesPart } from '../../shared/owed.mjs';
import { CASH_CODES, spendingAccounts } from '../chart.mjs';
import { trialBalance } from '../reports.mjs';

export const KEEPERS = ['Supervisor', 'Bookkeeper'];
export const PAYERS = ['Supervisor', 'Bookkeeper', 'Front desk', 'Cashier'];

export const ORIGINS = {
  Hotel: 'Hotel', Till: 'Till', Stock: 'Stock', Purchase: 'Purchases', Project: 'Projects', Cash: 'Cash and bank', Manual: 'By hand', Opening: 'Opening balances', Closing: 'Year end',
};
export const originOptions = [{ value: '', label: 'Every part' }, ...Object.entries(ORIGINS).map(([value, label]) => ({ value, label }))];

const MONTHS = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December'];
export const monthName = (period) => `${MONTHS[Number(period.slice(5, 7)) - 1]} ${period.slice(0, 4)}`;
export const lastDayOf = (period) => new Date(Date.UTC(Number(period.slice(0, 4)), Number(period.slice(5, 7)), 0)).toISOString().slice(0, 10);

/** A date in words, or as it was written when it is not a day of the calendar. */
export const dateText = (date) => showDate(date) || date;

export const plural = (count, one, many = `${one}s`) => `${count} ${count === 1 ? one : many}`;
export const typed = (text) => dec(parseMoney(String(text ?? '')).value || 0);

const ORDER = ['Expense', 'Asset', 'Liability', 'Equity', 'Income'];
const byKind = (a, b) => ORDER.indexOf(a.Kind) - ORDER.indexOf(b.Kind) || a.Code.localeCompare(b.Code);

/** The accounts and funds a person chooses from. `ctx` says which parts the business uses, for what a voucher can pay. */
export function useChart(store, ctx = {}) {
  const read = useLoad(async () => {
    const [accounts, funds] = await Promise.all([store.list('account'), store.can('read', 'fund') ? store.list('fund') : []]);
    return { accounts: accounts.map((entry) => entry.data).sort((a, b) => a.Code.localeCompare(b.Code)), funds: funds.map((entry) => entry.data) };
  }, [store]);
  const { accounts = [], funds = [] } = read.value ?? {};
  const names = useMemo(() => new Map(accounts.map((account) => [account.Code, account.Name])), [accounts]);
  const nameOf = useCallback((code) => [code, names.get(code)].filter(Boolean).join(' '), [names]);
  const used = accounts.filter((account) => !account.Inactive);
  const option = (account) => ({ id: account.Code, code: account.Code, title: `${account.Code} ${account.Name}`, sub: account.Group });
  return {
    ...read, accounts, nameOf, options: used.map(option), spending: spendingAccounts(used, { projects: usesPart(store, ctx, 'construction') }).sort(byKind).map(option),
    cash: used.filter((account) => CASH_CODES.includes(account.Code) || account.Group === 'Cash and bank').map((account) => ({ value: account.Code, label: `${account.Code} ${account.Name}` })),
    funds: funds.filter((fund) => !fund.Inactive).map((fund) => ({ value: fund.Code, label: fund.Name })),
  };
}

/** What every account holds now by its code, debits less credits. */
export function useBalances(store) {
  const { value } = useLoad(async () => {
    const { rows } = await trialBalance(store);
    return new Map(rows.map((row) => [row.code, dec(row.debit).sub(dec(row.credit))]));
  }, [store]);
  return value;
}

/** Names of the projects, for lines that belong to one. Empty in a business without projects. */
export function useProjectNames(store) {
  const { value } = useLoad(async () => {
    const rows = store.definition('project') && store.can('read', 'project') ? await store.list('project') : [];
    return new Map(rows.map((entry) => [entry.id, entry.data.Name]));
  }, [store]);
  return value ?? new Map();
}

/** The record open over a list: the one the address names, or the one picked. Closing a record from the address goes back to the plain list. */
export function useShown(params, leave) {
  const [shown, setShown] = useState(params.id ?? '');
  return [shown, (id) => { setShown(id); if (!id && params.id) leave(); }];
}
