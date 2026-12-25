// Journal entries: by hand, reversed, and the balances a business starts with.
import { CODES } from '../chart.mjs';
import { isDay } from '../../../shell/dates.mjs';
import { ZERO, amount, cents, command, compare, create, dateToUndo, dated, fail, find, isBlank, moneyFrom, needText, pastDate, textOf, vatClaimOn } from './common.mjs';

const MAX_LINES = 200;
const PARTS = { Hotel: 'the hotel part', Till: 'the till', Stock: 'the stock part', Purchase: 'the purchasing part', Project: 'the project part' };

/** The step that posts one journal entry. `lines` are stored lines: { Account, Debit, Credit, Memo, Party, Project, Fund }. */
export function journalStep(id, { date, key, origin, description, lines, sourceId, reverses, taxSetting, approval }) {
  if (lines.length < 2) fail('A journal entry needs at least two lines.', 'lines');
  if (lines.length > MAX_LINES) fail(`A journal entry holds at most ${MAX_LINES} lines. Split it.`, 'lines');
  const [debit, credit] = ['Debit', 'Credit'].map((side) => lines.reduce((sum, line) => sum.add(amount(line[side])), ZERO));
  if (!debit.eq(credit)) fail(`Debits are ${debit.toFixed(2)} and credits are ${credit.toFixed(2)}. They must be equal.`, 'lines');
  return create('journal', id, { ...dated(date), Key: key, Origin: origin, Description: description, Lines: lines.map(cleanLine), SourceId: sourceId, Reverses: reverses, TaxSetting: taxSetting, Approval: approval });
}

function cleanLine({ Account, Debit, Credit, Memo, Party, Project, Fund }) {
  const more = Object.entries({ Memo, Party, Project, Fund }).filter(([, value]) => !isBlank(value));
  return { Account, Debit: cents(Debit), Credit: cents(Credit), ...Object.fromEntries(more) };
}

/** A line from debits less credits: above zero is a debit, below zero a credit. */
export const signedLine = (Account, value, more = {}) => {
  const found = amount(value).round(2);
  return found.cmp(ZERO) >= 0 ? { Account, Debit: found.toNumber(), Credit: 0, ...more } : { Account, Debit: 0, Credit: found.neg().toNumber(), ...more };
};

/** The other side of every line. */
export const opposite = (lines) => lines.map((line) => ({ ...line, Debit: line.Credit, Credit: line.Debit }));

/** Refuses codes that are not on the chart or are no longer used. */
export async function checkCodes(store, accounts, funds = []) {
  const listed = new Map((await store.list('account')).map(({ data }) => [data.Code, data]));
  for (const code of accounts) {
    if (isBlank(code)) fail('Choose the account of every line.', 'lines');
    if (!listed.has(code)) fail(`The account ${code} is not in the chart of accounts.`, 'lines');
    if (listed.get(code).Inactive) fail(`The account ${code} ${listed.get(code).Name} is no longer used.`, 'lines');
  }
  const named = funds.filter((code) => !isBlank(code));
  if (named.length === 0) return;
  const known = new Set((await store.list('fund')).filter(({ data }) => !data.Inactive).map(({ data }) => data.Code));
  const missing = named.find((code) => !known.has(code));
  if (missing) fail(`The fund ${missing} is not on the list of funds.`, 'lines');
}

function typedLine(line) {
  const [debit, credit] = [moneyFrom(line.debit, 'lines', 'The debit'), moneyFrom(line.credit, 'lines', 'The credit')];
  if (debit.isZero() === credit.isZero()) fail('Each line has either a debit or a credit.', 'lines');
  return { Account: line.account, Debit: debit, Credit: credit, Memo: line.memo, Party: line.party, Project: line.project, Fund: line.fund };
}

/** { date, description, lines: [{ account, debit, credit, memo, party, project, fund }] } */
export async function postEntry(store, input, ctx) {
  const date = await pastDate(store, input, ctx);
  const description = needText(input.description, 'Write what this entry is for.', 'description');
  const lines = (input.lines ?? []).map(typedLine);
  await checkCodes(store, lines.map((line) => line.Account), lines.map((line) => line.Fund));
  const claimsVat = lines.some((line) => line.Account === CODES.inputVat && !line.Debit.isZero());
  const taxSetting = claimsVat ? await vatClaimOn(store, date, 'lines') : undefined;
  const id = ctx.id();
  return command(ctx, input, [journalStep(id, { date, key: `manual:${id}`, origin: 'Manual', description, lines, taxSetting })], { id, date });
}

/** What a later year brought to retained earnings started from this one, so it is taken back before this one changes. `entries` are those of Origin Closing. */
export function refuseBeforeClosedYear(entries, year, field) {
  const reversed = new Set(entries.map(({ data }) => data.Reverses));
  const later = entries.filter(({ id, data }) => data.Origin === 'Closing' && !data.Reverses && !reversed.has(id) && Number(data.BusinessDate.slice(0, 4)) > Number(year))
    .sort((a, b) => compare(b.data.BusinessDate, a.data.BusinessDate));
  if (later.length === 0) return;
  const last = later[0].data.BusinessDate.slice(0, 4);
  const numbers = later.filter(({ data }) => data.BusinessDate.startsWith(last)).map(({ data }) => data.Number).join(' and ');
  fail(`The year ${last} is closed already. First reverse the entry ${numbers} in the journal, then close ${year} and ${last} again, in this order.`, field);
}

/** { entry, reason, date }: posts the exact opposite. An entry another part posted is corrected in that part. */
export async function reverseEntry(store, input, ctx) {
  const entry = await find(store, 'journal', input.entry, 'Choose the entry to reverse.', 'entry');
  const { data } = entry;
  // The day posting of a part never comes to a day that does not exist, so nothing else can take such an entry back.
  if (PARTS[data.Origin] && isDay(data.BusinessDate)) fail(`This entry was posted by ${PARTS[data.Origin]}. Correct it there, then post the day again.`, 'entry');
  if (data.Origin === 'Cash' && (await store.get(data.SourceId))?.state !== 'Voided') fail('This entry belongs to a cash voucher or a bank deposit. Void that instead.', 'entry');
  if (data.Reverses) fail('This entry is itself a reversal. Post the right entry instead.', 'entry');
  const reason = needText(input.reason, 'Write the reason.', 'reason');
  if (data.Origin === 'Closing') refuseBeforeClosedYear(await store.list('journal', { where: { Origin: 'Closing' } }), data.BusinessDate.slice(0, 4), 'entry');
  // Dated in another year, the reversal of a year end would leave last year's income in this year's reports.
  const date = await dateToUndo(store, data.BusinessDate, data.Origin === 'Closing' ? { date: data.BusinessDate } : input, ctx);
  if (date < data.BusinessDate) fail('The reversal cannot be dated before the entry it reverses.', 'date');
  const id = ctx.id();
  return command(ctx, input, [await reversal(store, entry, { id, date, reason })], { id, date });
}

export async function reversal(store, entry, { id, date, reason }) {
  const done = await store.list('journal', { where: { Reverses: entry.id } });
  if (done.length > 0) fail(`This entry was already reversed by ${done[0].data.Number}.`, 'entry');
  return journalStep(id, {
    date, key: `reverse:${entry.id}`, origin: entry.data.Origin, sourceId: entry.data.SourceId, reverses: entry.id,
    description: `Reversal of ${entry.data.Number}: ${reason}`, lines: opposite(entry.data.Lines),
  });
}

/** { date, lines: [{ account, debit, credit, party, fund }], balanceTo }: what is left over goes to the owner's capital. */
export async function openingBalances(store, input, ctx) {
  const date = await pastDate(store, input, ctx);
  const held = (await store.list('journal', { where: { Origin: 'Opening' } })).sort((a, b) => compare(a.createdAt, b.createdAt));
  const reversed = new Set(held.map(({ data }) => data.Reverses));
  const standing = held.find((entry) => !entry.data.Reverses && !reversed.has(entry.id));
  if (standing) fail(`The opening balances are already posted as ${standing.data.Number}. Reverse that entry first.`);

  const lines = (input.lines ?? []).map(typedLine);
  const left = lines.reduce((sum, line) => sum.add(line.Credit).sub(line.Debit), ZERO);
  const balanceTo = textOf(input.balanceTo) || CODES.ownerEquity;
  if (!left.isZero()) lines.push(signedLine(balanceTo, left, { Memo: 'Opening balances, difference' }));
  await checkCodes(store, lines.map((line) => line.Account), lines.map((line) => line.Fund));
  const id = ctx.id();
  const step = journalStep(id, { date, key: `opening:${held.length + 1}`, origin: 'Opening', description: textOf(input.description) || 'Opening balances', lines });
  return command(ctx, input, [step], { id, date, balancedBy: left.neg().toNumber() });
}
