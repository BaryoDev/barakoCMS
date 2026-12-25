// The desk of the owner: money paid out and brought to the bank, entries by hand, the days put in the books, and months and years that are closed.
import { KEEPER, OWNER } from './shop.mjs';
import { cents, lastDayOf, monthOf, partOf, pesos, plus, sum } from './numbers.mjs';
import { BOOKS } from './record.mjs';

const EXPENSES = ['6050', '6010', '6020', '6030'];
const KEPT_IN = { [BOOKS.cash]: false, [BOOKS.cheque]: true };

const paper = (shop, data) => {
  shop.record.papers.push(data);
  shop.record.enter(data.date, data.amounts);
  if (data.shift) shop.record.shifts.get(data.shift).outs.push(data);
  return data;
};

/** A paper that is taken back stands beside its opposite in the books. */
function takeBack(shop, one) {
  one.isVoid = true;
  shop.record.enter(one.date, Object.fromEntries(Object.entries(one.amounts).map(([account, amount]) => [account, 0 - amount])));
}

export async function payVoucher(shop, shift) {
  const { record, chance } = shop;
  const isFromDrawer = Boolean(shift) && chance.is(0.6);
  const [from, date] = isFromDrawer ? [BOOKS.cash, shift.date] : [BOOKS.bank, chance.is(0.1) ? shop.earlierDay() : shop.today];
  const amounts = Array.from({ length: chance.from(1, 3) }, () => [chance.one(shop.expenses ?? EXPENSES), chance.from(500, 60000)]);
  const vat = record.tax(date).vat > 0 && chance.is(0.3) ? partOf(sum(amounts, ([, amount]) => amount), 12, 100) : 0;
  const total = sum(amounts, ([, amount]) => amount) + vat;
  const input = { date, payee: `Payee ${chance.from(1, 9)}`, purpose: 'Running the shop', paidFrom: isFromDrawer ? 'Cash' : from, lines: amounts.map(([account, amount]) => ({ account, amount: pesos(amount) })), ...(vat > 0 && { inputVat: pesos(vat) }) };
  const made = await shop.act('payVoucher', input, { user: OWNER, shift: isFromDrawer ? shift.id : null });
  if (!made) return;
  shop.same('voucher: amount', total, cents(made.result.amount));
  const sums = { [from]: 0 - total };
  for (const [account, amount] of [...amounts, [BOOKS.inputVat, vat]]) sums[account] = (sums[account] ?? 0) + amount;
  const one = paper(shop, { id: made.result.id, kind: 'voucher', date, amount: total, inside: total, amounts: sums, shift: isFromDrawer ? shift.id : null });
  if (chance.is(0.1) && await shop.act('voidVoucher', { voucher: one.id, reason: 'Paid twice', date }, { shift: one.shift })) takeBack(shop, one);
}

export async function bringToBank(shop, shift) {
  const { chance } = shop;
  const [name, from] = chance.weighted([[['Cash', BOOKS.cash], 5], [['Cheque', BOOKS.cheque], 2], [['Card', BOOKS.card], 2], [['EWallet', BOOKS.eWallet], 2]]);
  const isHere = from in KEPT_IN;
  if (isHere && !shift) return;
  const own = shift && shop.record.drawer(shift);
  const most = isHere ? (KEPT_IN[from] ? own.cheque : own.cash) : (shop.record.balances()[from] ?? 0);
  if (most < 2000) return;
  const amount = chance.from(1000, most);
  const fee = !isHere && chance.is(0.5) ? partOf(amount, 2, 100) : 0;
  const date = isHere ? shift.date : shop.today;
  const made = await shop.act('depositToBank', { date, from: name, bank: 'Rural Bank', amount: pesos(amount), ...(fee > 0 && { fee: pesos(fee) }) }, { shift: isHere ? shift.id : null });
  if (!made) return;
  const one = paper(shop, { id: made.result.id, kind: 'deposit', date, amount, inside: fee, amounts: { [from]: 0 - amount, [BOOKS.bank]: amount - fee, ...(fee > 0 && { [BOOKS.bankCharges]: fee }) }, shift: isHere ? shift.id : null, isCheque: KEPT_IN[from] });
  if (chance.is(0.1) && await shop.act('voidDeposit', { deposit: one.id, reason: 'The bank was closed', date }, { shift: one.shift })) takeBack(shop, one);
}

/** An entry by hand, some of them for an earlier day of an open month, and some of them taken back later. */
export async function writeEntry(shop, date = shop.chance.is(0.4) ? shop.earlierDay() : shop.today) {
  const { record, chance } = shop;
  const amount = chance.from(100, 90000);
  const [debit, credit] = chance.one([['6020', BOOKS.bank], [BOOKS.bank, BOOKS.capital], [BOOKS.overShort, BOOKS.cash], ['6030', BOOKS.payable]]);
  const made = await shop.act('postEntry', { date, description: 'By hand', lines: [{ account: debit, debit: pesos(amount) }, { account: credit, credit: pesos(amount) }] }, { user: chance.is(0.5) ? OWNER : KEEPER });
  if (!made) return;
  const one = { id: made.result.id, kind: 'entry', date, amount, amounts: { [debit]: amount, [credit]: 0 - amount } };
  record.papers.push(one);
  record.enter(date, one.amounts);
  if (!chance.is(0.2)) return;
  if (await shop.act('reverseEntry', { entry: one.id, reason: 'Written twice', date: shop.today })) {
    record.enter(shop.today, Object.fromEntries(Object.entries(one.amounts).map(([account, value]) => [account, 0 - value])));
    one.isReversed = true;
  }
}

/** Puts a day in the books, everything of the till and of the stock. */
export async function postDay(shop, day) {
  const { record } = shop;
  const own = ['Till', 'Stock'].map((part) => record.post(day, part)).filter(Boolean).length;
  const made = await shop.act('postWholeDay', { date: day });
  if (made) shop.same('posting: how many entries', own, made.result.entries, { day });
}

/** Days that are not in the books yet are posted by and by, and before the month is closed all of them. */
export async function catchUp(shop, { until = plus(shop.today, -1), all = false } = {}) {
  const { record, chance } = shop;
  const waiting = [...record.wanted.keys()].filter((day) => day <= until && !record.closed.has(monthOf(day)) && !(record.isPosted(day, 'Till') && record.isPosted(day, 'Stock'))).sort();
  for (const day of waiting) if (all || chance.is(0.7)) await postDay(shop, day);
}

/** The month before is closed some days into the new one, so that corrections still come into it. */
export async function closeMonth(shop, period, checks) {
  const { record } = shop;
  await catchUp(shop, { until: lastDayOf(period), all: true });
  if (!await shop.act('closeMonth', { period })) return false;
  record.closed.add(period);
  const date = lastDayOf(period);
  await shop.mistake('an entry in a closed month', 'postEntry', { date, description: 'Too late', lines: [{ account: BOOKS.bank, debit: 1 }, { account: BOOKS.capital, credit: 1 }] }, /closed/);
  await shop.mistake('closing a month twice', 'closeMonth', { period }, /already closed/);
  await checks.month(shop, period);
  return true;
}

export async function reopenMonth(shop, period) {
  const { record } = shop;
  if (!await shop.act('reopenMonth', { period, note: 'A bill came late' })) return;
  record.closed.delete(period);
}

/** Income and expenses of a year go to what the owner keeps. */
export async function closeYear(shop, year) {
  const { record } = shop;
  const held = record.balances({ to: `${year}-12-31` });
  const open = Object.entries(held).filter(([account, amount]) => account >= '4' && amount !== 0);
  if (open.length === 0) return shop.mistake('closing a year with nothing left to close', 'closeYear', { year }, /already closed/);
  const made = await shop.act('closeYear', { year });
  if (!made) return;
  const earned = 0 - sum(open, ([, amount]) => amount);
  shop.same('closing the year: what was earned', earned, cents(made.result.netIncome));
  record.closings.push({ year, amounts: { ...Object.fromEntries(open.map(([account, amount]) => [account, 0 - amount])), [BOOKS.retained]: 0 - earned } });
  record.enter(`${year}-12-31`, record.closings.at(-1).amounts);
  await shop.mistake('closing a year twice', 'closeYear', { year }, /already closed/);
}
