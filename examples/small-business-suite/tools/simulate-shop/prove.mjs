// Proof that the checks see what they should: one centavo is changed on purpose, first in every number of every answer, then in the entries themselves.
import { ANSWERS } from './answers.mjs';
import { isCounted } from './expected.mjs';
import { plus } from './numbers.mjs';
import { firstDifference } from './shop.mjs';

/** Numbers that are copied from a list and not worked out, or that say the same as another number beside them. */
const NOT_WATCHED = /(^|\.)(creditLimit|limit|price|listPrice|reorderLevel|Sort|Factor|Tenders|LineNo|TermsDays|UnitPrice|LastSeq|CreditSeq|Seq|Price|Cost|UnitCost|ReorderLevel|keptPrice|pieces|Tendered|Change)$|(^|\.)(lists|Basket|shift|item)(\[\])?\.|lines\[\]\.(qty|Qty|LineTotal)$/;
const EACH = 3;
const ALL = { upTo: 1e7 };

function plain(value) {
  if (value === null || typeof value !== 'object') return value;
  if (typeof value.toNumber === 'function') return value.toNumber();
  if (value instanceof Map) return [...value].map(plain);
  if (Array.isArray(value)) return value.map(plain);
  return Object.fromEntries(Object.entries(value).map(([key, one]) => [key, plain(one)]));
}

/** Every number in a plain value: { holder, key, kind }, where kind is its place without the position in a list. */
function* numbersIn(value, kind = '') {
  if (value === null || typeof value !== 'object') return;
  for (const [key, one] of Object.entries(value)) {
    const place = Array.isArray(value) ? `${kind}[]` : kind ? `${kind}.${key}` : key;
    if (typeof one === 'number') yield { holder: value, key, kind: place };
    else yield* numbersIn(one, place);
  }
}

function answers(shop, checks) {
  const rows = [];
  for (const [name, { raw, args }] of checks.asked) {
    const { shape, own } = ANSWERS[name];
    const [answer, wanted] = [plain(raw), own(shop.record, args, shop)];
    if (firstDifference(wanted, shape(answer, args, shop))) continue;
    const seen = new Map();
    for (const { holder, key, kind } of numbersIn(answer)) {
      const tried = seen.get(kind) ?? { tried: 0, caught: 0 };
      if (tried.tried >= EACH || NOT_WATCHED.test(kind)) continue;
      const before = holder[key];
      holder[key] = Math.round((before + 0.01) * 10000) / 10000;
      const isCaught = Boolean(firstDifference(wanted, shape(answer, args, shop)));
      holder[key] = before;
      seen.set(kind, { tried: tried.tried + 1, caught: tried.caught + isCaught });
    }
    for (const [kind, { caught }] of seen) rows.push({ what: `answer ${name}: ${kind}`, isSeen: caught > 0, isAnswer: true });
  }
  return rows;
}

// --- Entries

const centavo = (amount) => Math.round((Number(amount) + 0.01) * 100) / 100;
const field = (name) => (data) => ({ ...data, [name]: centavo(data[name]) });
const oneLine = (data) => ({ ...data, Lines: data.Lines.map((line, i) => (i === 0 ? { ...line, [line.Debit > 0 ? 'Debit' : 'Credit']: centavo(line.Debit || line.Credit) } : line)) });
const oneRow = (name) => (data) => ({ ...data, Rows: data.Rows.map((row, i) => (i === 0 ? { ...row, [name]: centavo(row[name]) } : row)) });
/** Sales that are left out of what is owed. The amount itself is read from the sale again, so only this can go wrong. */
const leftOut = (data) => ({ ...data, Rows: [] });
const isLater = ({ data }) => data.Settles === 'Account';
const PLANTED = [
  ['payment', 'Amount', (entry) => entry.data.Kind === 'OnAccount', 'put on account'], ['payment', 'Amount', isLater, 'collected'], ['payment', 'Amount', (entry) => entry.data.MethodKind === 'Cash' && !isLater(entry), 'cash at the till'],
  ['payment', 'Amount', (entry) => entry.data.Kind === 'Refund', 'given back'], ['saleLine', 'LineTotal'], ['saleLine', 'VatAmount', ({ data }) => data.VatAmount > 0], ['saleLine', 'Cost'], ['saleLine', 'StockValue', ({ data }) => data.StockValue < 0],
  ['saleLine', 'StatutoryDiscount', ({ data }) => data.StatutoryDiscount > 0], ['receiptLine', 'LineTotal'], ['receiptLine', 'InputVat', ({ data }) => data.InputVat > 0], ['receiptLine', 'StockValue'], ['supplierPayment', 'Amount'], ['stockMove', 'StockValue'], ['stockMove', 'StockQty'],
  ['stockLevel', 'Value'], ['stockLevel', 'Balance'], ['shift', 'OpeningCash'], ['shift', 'CountedCash'], ['cashVoucher', 'Amount'], ['bankDeposit', 'Amount'],
].map(([type, name, wanted = () => true, what = '']) => ({ type, wanted, change: field(name), what: `${type}.${name}${what && `, ${what}`}` }));
/** Where each kept balance is changed, and how many days after its end somebody looks. What was owed then may be paid soon after. */
const KEPT = [['journal', oneRow('Debit')], ['stock', oneRow('Value')], ['receiptTotals', oneRow('Total')], ['tillAccounts', leftOut, 0]];

/** Runs the checks that could see an entry of this day, with findings of their own. Gives the names of those that saw something. */
async function look(shop, checks, day) {
  const { findings } = shop;
  shop.findings = new Map();
  try {
    const { today, record } = shop;
    await checks.all(['receivables', 'payables', 'stockAt', 'valuation'], { date: today });
    if (day !== today) await checks.all(['receivables', 'payables', 'stockAt'], { date: day });
    await checks.all(['stockNow', 'checkStock', 'soldList', 'byMeans', 'byDay', 'returnsAndVoids', 'movement', 'adjustments', 'boughtItems', 'vouchers', 'deposits', 'trial', 'sheet', 'dayPage', 'day', 'discounts'], { date: day, from: day, to: day });
    await checks.ask('trialTo', { to: today });
    for (const id of record.shiftsOn.get(day) ?? []) await checks.ask('shift', { id });
    return [...shop.findings.keys()].map((kind) => kind.split(' ')[0]);
  } finally {
    shop.findings = findings;
  }
}

async function planted(shop, checks, entries, change, day) {
  await shop.store.adopt({ put: entries.map((entry) => ({ ...entry, data: change(structuredClone(entry.data)) })) });
  try {
    return await look(shop, checks, day);
  } finally {
    await shop.store.adopt({ put: entries });
  }
}

/** A line of a ticket that was dropped or voided is in no figure. */
function isGood(record, { data }) {
  const slip = record.slips.get(data.Sale);
  return !slip || isCounted(slip);
}

export async function prove(shop, checks) {
  const rows = answers(shop, checks);
  const known = new Set(await look(shop, checks, shop.today));
  const add = async (what, entries, change, day) => {
    const seen = entries.length > 0 ? (await planted(shop, checks, entries, change, day)).filter((name) => !known.has(name)) : [];
    rows.push({ what: `${what}${entries.length > 0 ? '' : ' (there is no such entry)'}${seen.length > 0 ? `, by ${[...new Set(seen)].join(', ')}` : ''}`, isSeen: seen.length > 0 });
  };
  for (const { type, wanted, change, what } of PLANTED) {
    const all = (await shop.store.list(type, ALL)).filter((entry) => !['Voided', 'Open'].includes(entry.state) && isGood(shop.record, entry) && wanted(entry));
    const entry = all[Math.floor(all.length / 2)];
    await add(what, entry ? [entry] : [], change, entry?.data.BusinessDate ?? shop.today);
  }
  const journal = (await shop.store.list('journal', ALL))[5];
  await add('journal line', [journal], oneLine, journal.data.BusinessDate);
  await shop.keep();
  for (const [of, change, later = 2] of KEPT) {
    const parts = (await shop.store.list('keptBalance', { where: { Of: of }, ...ALL })).filter(({ data }) => data.Part > 0 && data.Rows.length > 0);
    const until = parts.map(({ data }) => data.Until).sort().at(-1);
    await add(`kept balance of ${of}`, parts.filter(({ data }) => data.Until === until), change, until && plus(until, later));
  }
  return rows;
}
