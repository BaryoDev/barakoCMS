// The books' reports. Pure: they read the store and give plain data, amounts as numbers with two decimals.
import { ACCOUNTS, CODES } from './chart.mjs';
import { whole } from '../../engine/whole.mjs';
import { ZERO, accountsOf, amount, balancesAt, compare, dayBefore, entriesOf, fundsAt, isIncomeOrExpense, journalMonths, linesOf, loadLedger, money, net, sumLines, total } from './ledger.mjs';
import { monthsOf } from './commands/periods.mjs';

const CASH_GROUP = ACCOUNTS.find((account) => account.Code === CODES.cash).Group;
const NO_FUND = { Code: '', Name: 'General (no fund named)', Kind: 'Unrestricted' };

const describe = (accounts, code) => {
  const account = accounts.get(code);
  return { code, name: account?.Name ?? '', kind: account?.Kind ?? '', group: account?.Group ?? '' };
};

/** Every account with a movement or a balance. Debits equal credits, or `balanced` says they do not. */
export async function trialBalance(store, { from, to } = {}) {
  const [accounts, opening, moved] = await Promise.all([accountsOf(store), from ? balancesAt(store, dayBefore(from)) : new Map(), from ? entriesOf(store, { from, to }).then((entries) => sumLines(linesOf(entries))) : balancesAt(store, to)]);
  const codes = [...new Set([...opening.keys(), ...moved.keys()])].sort(compare);
  const rows = codes.map((code) => {
    const before = net(opening.get(code));
    const { debit, credit } = moved.get(code) ?? { debit: ZERO, credit: ZERO };
    const balance = before.add(debit).sub(credit);
    return {
      ...describe(accounts, code), opening: money(before), debits: money(debit), credits: money(credit),
      debit: balance.cmp(ZERO) > 0 ? money(balance) : 0, credit: balance.cmp(ZERO) < 0 ? money(balance.neg()) : 0,
    };
  });
  const totals = Object.fromEntries(['debits', 'credits', 'debit', 'credit'].map((name) => [name, money(total(rows.map((row) => row[name])))]));
  return { from: from ?? null, to: to ?? null, rows, totals, balanced: totals.debit === totals.credit && totals.debits === totals.credits };
}

/** One account, line by line, with a running balance on the account's normal side. */
export async function ledger(store, { account, from, to, project, fund, party }) {
  const filter = { account, project, fund, party };
  // Balances are kept by account and fund. With a project or a person everything before the first day is read.
  const isKept = !project && !party;
  const [{ accounts, entries }, before] = await Promise.all([loadLedger(store, { from, to }), from ? openingOf(store, filter, dayBefore(from), isKept) : ZERO]);
  const sign = accounts.get(account)?.Normal === 'Credit' ? (value) => value.neg() : (value) => value;
  const opening = sign(before);
  let running = opening;
  const rows = [...linesOf(entries, { ...filter, from, to })].map(({ entry, line, debit, credit }) => {
    running = running.add(sign(debit.sub(credit)));
    return { ...head(entry), memo: line.Memo ?? '', party: line.Party ?? '', project: line.Project ?? '', fund: line.Fund ?? '', debit: money(debit), credit: money(credit), balance: money(running) };
  });
  return { account: describe(accounts, account), from: from ?? null, to: to ?? null, opening: money(opening), rows, closing: money(running) };
}

async function openingOf(store, filter, to, isKept) {
  const { account, fund } = filter;
  if (!isKept) return net(sumLines(linesOf(await entriesOf(store, { to }), filter)).get(account));
  if (fund === undefined) return net((await balancesAt(store, to)).get(account));
  return net((await fundsAt(store, to)).get(JSON.stringify([fund, account])));
}

const head = ({ id, data }) => ({ id, number: data.Number ?? '', date: data.BusinessDate, origin: data.Origin, description: data.Description });

/** Income less expenses between two dates, both included. Year-end closing entries are left out. */
export async function incomeStatement(store, { from, to, project, fund } = {}) {
  const { accounts, entries } = await loadLedger(store, { from, to });
  const sums = sumLines(linesOf(entries, { from, to, project, fund, skipClosing: true }));
  const income = section(accounts, sums, 'Income');
  const expenses = section(accounts, sums, 'Expense');
  return { from: from ?? null, to: to ?? null, income, expenses, netIncome: money(amount(income.total).sub(amount(expenses.total))) };
}

/** The accounts of one kind in their groups, each amount positive on the side that kind grows on. */
function section(accounts, sums, kind) {
  const groups = new Map();
  for (const [code, account] of accounts) {
    if (account.Kind !== kind || !sums.has(code)) continue;
    const balance = net(sums.get(code));
    const value = kind === 'Asset' || kind === 'Expense' ? balance : balance.neg();
    if (value.isZero()) continue;
    const group = account.Group ?? '';
    groups.set(group, [...(groups.get(group) ?? []), { code, name: account.Name, amount: money(value) }]);
  }
  const listed = [...groups].map(([name, rows]) => ({ name, rows, total: money(total(rows.map((row) => row.amount))) }));
  return { groups: listed, total: money(total(listed.map((group) => group.total))) };
}

/** What the business has and owes at the end of a day. Income not yet closed into equity shows as current earnings. */
export async function balanceSheet(store, { to } = {}) {
  const [accounts, sums] = await Promise.all([accountsOf(store), balancesAt(store, to)]);
  return { ...sheetOf(accounts, sums), to: to ?? null };
}

function sheetOf(accounts, sums) {
  const assets = section(accounts, sums, 'Asset');
  const liabilities = section(accounts, sums, 'Liability');
  const equity = section(accounts, sums, 'Equity');
  const earned = [...sums].filter(([code]) => isIncomeOrExpense(accounts.get(code))).reduce((sum, [, value]) => sum.sub(net(value)), ZERO);
  const claims = amount(liabilities.total).add(amount(equity.total)).add(earned);
  return { assets, liabilities, equity, currentEarnings: money(earned), totalLiabilitiesAndEquity: money(claims), balanced: amount(assets.total).eq(claims) };
}

/** Money in and out of the cash and bank accounts, or of one of them. */
export async function cashBook(store, { from, to, account } = {}) {
  const [{ accounts, entries }, before] = await Promise.all([loadLedger(store, { from, to }), from ? balancesAt(store, dayBefore(from)) : new Map()]);
  const codes = account ? [account] : [...accounts].filter(([, held]) => held.Group === CASH_GROUP).map(([code]) => code);
  const books = codes.map((code) => {
    const opening = net(before.get(code));
    let running = opening;
    const rows = [...linesOf(entries, { account: code, from, to })].map(({ entry, line, debit, credit }) => {
      running = running.add(debit).sub(credit);
      return { ...head(entry), memo: line.Memo ?? '', in: money(debit), out: money(credit), balance: money(running) };
    });
    return {
      ...describe(accounts, code), opening: money(opening), rows,
      in: money(total(rows.map((row) => row.in))), out: money(total(rows.map((row) => row.out))), closing: money(running),
    };
  }).filter((book) => book.rows.length > 0 || book.opening !== 0 || account);
  const sum = (name) => money(total(books.map((book) => book[name])));
  return { from: from ?? null, to: to ?? null, books, totals: { opening: sum('opening'), in: sum('in'), out: sum('out'), closing: sum('closing') } };
}

/** The people of the business by the sign-in they use. */
export async function namesOf(store) {
  const staff = store.can('read', 'staff') ? await store.list('staff') : [];
  return new Map(staff.filter(({ data }) => data.UserId).map(({ data }) => [data.UserId, data.Name]));
}
/** Who wrote an entry. The store knows it for one that an earlier edition wrote without its sign-in, as long as nobody changed the entry since. */
export const writerOf = (names, { data, createdBy }) => names.get(data.EnteredBy ?? createdBy) ?? '';

/** The entries between two dates, each with its lines. */
export async function journalList(store, { from, to, origin } = {}) {
  // An entry may be taken back after the last day asked for. A reversal is never dated before what it reverses.
  const [{ accounts, entries }, names, reversals] = await Promise.all([
    loadLedger(store, { from, to }), namesOf(store), whole(store, 'journal', { where: { Reverses: { ne: '' }, ...(from && { BusinessDate: { gte: from } }) } }),
  ]);
  const reversedBy = new Map(reversals.map(({ id, data }) => [data.Reverses, id]));
  const rows = entries
    .filter(({ data }) => !origin || data.Origin === origin)
    .map((entry) => ({
      ...head(entry), by: writerOf(names, entry), reverses: entry.data.Reverses ?? '',
      reversedBy: reversedBy.get(entry.id) ?? '',
      total: money(total(entry.data.Lines.map((line) => line.Debit))),
      lines: entry.data.Lines.map((line) => ({ ...line, name: accounts.get(line.Account)?.Name ?? '' })),
    }));
  return { from: from ?? null, to: to ?? null, rows, total: money(total(rows.map((row) => row.total))) };
}

/** 'Yes', 'No' or 'Part': whether the business was registered for VAT on the days from one date to another. */
async function registeredIn(store, { from, to }) {
  const settings = (await store.list('taxSetting')).map(({ data }) => data).filter((data) => (!to || data.EffectiveFrom <= to) && !(from && data.ReplacedOn && data.ReplacedOn <= from));
  const registered = settings.filter((data) => data.VatRegistered).length;
  if (registered === 0) return 'No';
  return registered === settings.length ? 'Yes' : 'Part';
}

/** Figures for the bookkeeper to work from. This is not a tax return. */
export async function vatSummary(store, { from, to } = {}) {
  const { accounts, entries } = await loadLedger(store, { from, to });
  const byOrigin = (code, sign) => {
    const sums = sumLines(linesOf(entries, { from, to, account: code }), ({ entry }) => entry.data.Origin);
    return [...sums].map(([origin, value]) => ({ origin, amount: money(net(value).mul(sign)) })).filter((row) => row.amount !== 0);
  };
  const output = byOrigin(CODES.outputVat, -1);
  const input = byOrigin(CODES.inputVat, 1);
  const income = section(accounts, sumLines(linesOf(entries, { from, to, skipClosing: true })), 'Income');
  const [outputVat, inputVat] = [output, input].map((rows) => total(rows.map((row) => row.amount)));
  return {
    from: from ?? null, to: to ?? null, output, input, outputVat: money(outputVat), inputVat: money(inputVat), difference: money(outputVat.sub(inputVat)),
    income: income.total, registered: await registeredIn(store, { from, to }), note: 'Figures for the bookkeeper only. Not a tax return.',
  };
}

/** For a non-profit: what each fund began with, received, spent, moved and holds. */
export async function activitiesByFund(store, { from, to } = {}) {
  const [{ accounts, entries }, listed, before, after] = await Promise.all([loadLedger(store, { from, to }), store.list('fund'), from ? fundsAt(store, dayBefore(from)) : new Map(), fundsAt(store, to)]);
  const funds = [NO_FUND, ...listed.map((entry) => entry.data).sort((a, b) => compare(a.Code, b.Code))].map((fund) => {
    const sums = sumLines(linesOf(entries, { from, to, fund: fund.Code, skipClosing: true }));
    const income = section(accounts, sums, 'Income');
    const expenses = section(accounts, sums, 'Expense');
    const opening = netAssets(accounts, before, fund.Code);
    const closing = netAssets(accounts, after, fund.Code);
    const change = amount(income.total).sub(amount(expenses.total));
    return {
      code: fund.Code, name: fund.Name, kind: fund.Kind, opening: money(opening), income, expenses, change: money(change),
      moved: money(closing.sub(opening).sub(change)), closing: money(closing),
    };
  }).filter((fund) => fund.code !== '' || fund.closing !== 0 || fund.opening !== 0 || fund.income.total !== 0 || fund.expenses.total !== 0);
  return { from: from ?? null, to: to ?? null, funds, unrestricted: fundTotals(funds, 'Unrestricted'), restricted: fundTotals(funds, 'Restricted'), all: fundTotals(funds) };
}

function netAssets(accounts, sums, fund) {
  return [...sums].map(([key, sum]) => [...JSON.parse(key), sum]).filter(([held]) => held === fund).map(([, code, sum]) => [code, sum])
    .filter(([code]) => isIncomeOrExpense(accounts.get(code)) || accounts.get(code)?.Kind === 'Equity')
    .reduce((sum, [, value]) => sum.sub(net(value)), ZERO);
}

function fundTotals(funds, kind) {
  const chosen = funds.filter((fund) => !kind || fund.kind === kind);
  const sum = (read) => money(total(chosen.map(read)));
  return {
    opening: sum((fund) => fund.opening), income: sum((fund) => fund.income.total), expenses: sum((fund) => fund.expenses.total),
    change: sum((fund) => fund.change), moved: sum((fund) => fund.moved), closing: sum((fund) => fund.closing),
  };
}

export async function voucherList(store, { from, to, all = false } = {}) {
  return papers(store, 'cashVoucher', { from, to, all }, ({ data }) => ({ payee: data.Payee, purpose: data.Purpose, paidFrom: data.PaidFrom, reference: data.Reference ?? '', lines: data.Lines }));
}

export async function depositList(store, { from, to, all = false } = {}) {
  return papers(store, 'bankDeposit', { from, to, all }, ({ data }) => ({ fromAccount: data.FromAccount, bankAccount: data.BankAccount, bank: data.Bank ?? '', reference: data.Reference ?? '', fee: data.Fee ?? 0 }));
}

async function papers(store, type, { from, to, all }, more) {
  const days = from || to ? { BusinessDate: { ...(from && { gte: from }), ...(to && { lte: to }) } } : {};
  const [held, names] = await Promise.all([whole(store, type, { where: days }), namesOf(store)]);
  const rows = held
    .filter(({ state }) => all || state === 'Posted')
    .map((entry) => ({ id: entry.id, number: entry.data.Number ?? '', date: entry.data.BusinessDate, amount: entry.data.Amount, voided: entry.state === 'Voided', voidReason: entry.data.VoidReason ?? '', shift: entry.data.Shift ?? '', by: writerOf(names, entry), ...more(entry) }))
    .sort((a, b) => compare(a.date, b.date) || compare(a.number, b.number));
  return { from: from ?? null, to: to ?? null, rows, total: money(total(rows.filter((row) => !row.voided).map((row) => row.amount))) };
}

/** The months that hold entries, and whether each is closed. */
export async function months(store) {
  const [{ months: used, wrong }, closes, names] = await Promise.all([journalMonths(store), store.list('periodClose'), namesOf(store)]);
  const closed = new Map(closes.filter((entry) => entry.state === 'Closed').map((entry) => [entry.data.Period, entry]));
  const opened = new Map(closes.filter((entry) => entry.state === 'Reopened').sort((a, b) => compare(a.updatedAt, b.updatedAt)).map(({ data }) => [data.Period, names.get(data.ReopenedBy) ?? '']));
  const periods = [...new Set([...monthsOf(used.keys()), ...closed.keys()])].sort(compare);
  return {
    rows: periods.map((period) => ({
      period, closed: closed.has(period), closedBy: closerOf(names, closed.get(period)), openedBy: closed.has(period) ? '' : opened.get(period) ?? '', close: closed.get(period)?.id ?? null,
      entries: used.get(period) ?? 0,
    })), wrongDates: wrong.map(head),
  };
}
const closerOf = (names, close) => (close ? names.get(close.data.EnteredBy) ?? close.data.ClosedBy ?? '' : '');
