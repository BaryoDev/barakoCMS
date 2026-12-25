// What happens at the till: sales of every kind, money that comes later, goods that come back, and tickets that wait.
import { CASHIERS, SUPERVISOR } from './shop.mjs';
import { cents, monthOf, pesos, plus, sum, units } from './numbers.mjs';
import { isMoney } from './record.mjs';
import { discountFor, discountInput, fillTicket, lineInput, priceTicket, shortOf } from './tickets.mjs';

const REFERENCED = new Set(['EWallet', 'Card', 'BankTransfer']);
const clockOf = (shop) => (shop.now.getUTCHours() + 8) % 24;
const atDrawer = (shift) => ({ user: shift.user, shift: shift.id });

export const payInput = (shop, { means, amount, tendered }) => ({
  method: shop.ids[means], ...(amount !== undefined && { amount: pesos(amount) }), ...(tendered !== undefined && { tendered: pesos(tendered) }),
  ...(REFERENCED.has(means) && { reference: `REF${shop.chance.from(100000, 999999)}` }), ...(means === 'Cheque' && { bank: 'Rural Bank', chequeNumber: String(shop.chance.from(1000, 9999)) }),
});

const anyMeans = (chance) => chance.weighted([['Cash', 74], ['EWallet', 13], ['Card', 8], ['Cheque', 2], ['BankTransfer', 3]]);

/** How a customer pays: [{ means, amount, tendered }]. `onAccount` is the part that is paid later. */
function payFor(chance, total, onAccount = 0) {
  const pays = [];
  let left = total - onAccount;
  if (left > 20000 && chance.is(0.06)) {
    const first = chance.from(100, left - 100);
    pays.push({ means: chance.one(['EWallet', 'Card']), amount: first });
    left -= first;
  }
  if (left > 0) {
    const means = anyMeans(chance);
    pays.push({ means, amount: left, ...(means === 'Cash' && { tendered: Math.ceil(left / 10000) * 10000 }) });
  }
  if (onAccount > 0) pays.push({ means: 'OnCredit', amount: onAccount });
  return pays;
}

// --- Selling

/** The part a customer puts on account, and whether somebody has to agree to it. */
async function creditFor(shop, customer, total) {
  const { chance, record } = shop;
  const owed = record.owedBy(customer.id);
  const room = customer.limit === null ? 0 : customer.limit - owed;
  let part = chance.is(0.7) ? total : chance.from(1, total);
  // To the centavo: exactly what is left of the limit must pass, and one more must not.
  if (room > 1 && room < total && chance.is(0.5)) part = chance.is(0.5) ? room : room + 1;
  return { part, isOver: customer.limit === null || part > room };
}

export async function sellOne(shop, shift, { count, customer: wanted, onAccount } = {}) {
  const { chance, record } = shop;
  const spec = fillTicket(shop, count ?? linesFor(shop));
  const discount = discountFor(shop, spec);
  const ticket = priceTicket(shop, spec, discount, shift.date);
  if (ticket.total <= 0) return null;
  const isKnown = Boolean(wanted) || chance.is(0.2);
  const customer = wanted ?? (isKnown ? chance.one([...record.customers.values()]) : null);
  const credit = customer && (onAccount ?? chance.is(0.6)) ? await creditFor(shop, customer, ticket.total) : { part: 0, isOver: false };
  const pays = payFor(chance, ticket.total, credit.part);
  const dueDate = credit.part > 0 && chance.is(0.15) ? plus(shift.date, chance.from(1, 60)) : undefined;
  const input = { lines: spec.map(lineInput), discount: discountInput(discount), customer: customer?.id, dueDate, payments: pays.map((pay) => payInput(shop, pay)) };
  if (credit.part > 0 && credit.isOver && ticket.cut === 0) await shop.mistake('a sale over the credit limit', 'sell', input, /credit limit/, atDrawer(shift));
  if (ticket.cut > 0 || credit.isOver) input.approvedBy = shop.staff(SUPERVISOR);
  if (chance.is(0.03)) await checkQuote(shop, shift, input, ticket);
  return finishSale(shop, shift, { name: 'sell', input, ticket, pays, customer: customer?.id, dueDate, spec });
}

/** Between 1 and 8 lines, or about as many as were asked for. */
function linesFor({ chance, options: { lines } }) {
  if (lines) return Math.max(1, lines + chance.from(-3, 3));
  return chance.weighted([[1, 24], [2, 22], [3, 17], [4, 12], [5, 9], [6, 7], [7, 5], [8, 4]]);
}

async function checkQuote(shop, shift, input, ticket) {
  const { quote } = await import('../../web/parts/pos/commands.mjs');
  shop.store.user = shop.users[shift.user];
  const { totals, cut } = await quote(shop.store, input, { ...shop.ctxOf(shift.user, shift.id), businessDate: shift.date });
  shop.same('quote', [ticket.total, sum(ticket.lines, (line) => line.amounts.vat), ticket.cut], [cents(totals.total), cents(totals.vat), cents(cut)], { input });
}

/** Runs what finishes a sale and writes it down. `slip` is one that waited: a held ticket or a layaway. */
async function finishSale(shop, shift, { name, input, ticket, pays, customer, dueDate, spec, slip = null }) {
  const { record } = shop;
  const place = slip?.place ?? shop.ids.store;
  const { short, aside } = shortOf(shop, spec, place, slip?.id);
  if (shop.options.belowZero === 'Refuse' && short + aside > 0) {
    await shop.mistake('goods that are not there', name, input, /on hand/, atDrawer(shift));
    return null;
  }
  const made = await shop.act(name, input, atDrawer(shift));
  if (!made) return null;
  const { result, steps } = made;
  const onAccount = pays.find((pay) => !isMoney(pay))?.amount ?? 0;
  const lineIds = steps.filter((step) => step.contentType === 'saleLine').map((step) => step.id);
  const payIds = steps.filter((step) => step.contentType === 'payment' && step.op === 'create').map((step) => step.id);
  shop.same('sale: lines and payments made', [ticket.lines.length, pays.length], [lineIds.length, payIds.length], { input });
  shop.same('sale: what the till says', [ticket.total, sum(pays, (pay) => (pay.tendered ?? pay.amount) - pay.amount), onAccount, short, aside], [cents(result.total), cents(result.change), cents(result.onAccount), said(result, /needed\.$/), said(result, /put aside for a layaway/)], { input });
  const sale = slip ?? { id: result.id, kind: 'Sale', pays: [], returns: [], place };
  record.open.delete(sale.id);
  const saved = await shop.entry(sale.id);
  Object.assign(sale, {
    state: 'Completed', date: shift.date, shift: shift.id, cashier: shift.user, customer, number: saved.Number, clock: clockOf(shop), lines: ticket.lines.map((line, i) => ({ ...line, id: lineIds[i] })), use: ticket.use,
    due: onAccount > 0 ? dueDate ?? plus(shift.date, record.customers.get(customer).days) : '',
  });
  record.addSlip(sale);
  pays.forEach((pay, i) => record.addPay(sale, { id: payIds[i], kind: isMoney(pay) ? 'Payment' : 'OnAccount', means: pay.means, amount: pay.amount, date: shift.date, shift: shift.id }));
  record.finish(sale);
  if (onAccount > 0) shop.same('sale: the day it is due', sale.due, saved.DueDate, { input });
  await checkLines(shop, sale);
  return sale;
}

const said = (result, words) => result.warnings.filter((text) => words.test(text)).length;

/** Every line as it is kept, against the shop's own arithmetic. */
export async function checkLines(shop, slip) {
  for (const line of slip.lines) {
    const kept = await shop.entry(line.id);
    const { gross, lessVat, discount, vat, exempt, total } = line.amounts;
    const own = slip.kind === 'Return' ? [discount, vat, exempt, total, line.cost] : [gross, lessVat, discount, vat, exempt, total, line.cost];
    const off = cents(kept.StatutoryDiscount) + cents(kept.OtherDiscount) - cents(kept.DiscountBack);
    const found = [cents(kept.Gross), cents(kept.LessVat), off, cents(kept.VatAmount), cents(kept.ExemptSales), cents(kept.LineTotal), cents(kept.Cost)];
    shop.same(`${slip.kind}: line`, own, slip.kind === 'Return' ? found.slice(2) : found, { line, date: slip.date });
  }
}

// --- Tickets and layaways that wait

export async function holdTicket(shop, shift) {
  const { chance, record } = shop;
  const spec = fillTicket(shop, chance.from(1, 4), { plain: true });
  const ticket = priceTicket(shop, spec, null, shift.date);
  const label = `Ticket ${record.counts.parkTicket ?? 0}`;
  const made = await shop.act('parkTicket', { lines: spec.map(lineInput), label }, atDrawer(shift));
  if (!made) return;
  shop.same('held ticket: total', ticket.total, cents(made.result.total));
  const slip = { id: made.result.id, kind: 'Sale', state: 'Open', heldOn: shift.date, heldBy: shift.id, label, basket: spec, total: ticket.total, pays: [], returns: [], place: shop.ids.store };
  record.slips.set(slip.id, slip);
  record.open.add(slip.id);
}

const waiting = (shop, kind) => [...shop.record.open].map((id) => shop.record.slips.get(id)).filter((slip) => slip.kind === kind);

export async function finishTicket(shop, shift) {
  const { chance, record } = shop;
  const slip = chance.one(waiting(shop, 'Sale').filter((one) => one.heldOn <= shift.date));
  if (!slip) return;
  if (chance.is(0.35)) {
    if (!await shop.act('dropTicket', { ticket: slip.id, reason: 'The customer did not come back' }, atDrawer(shift))) return;
    Object.assign(slip, { state: 'Cancelled', date: slip.heldOn });
    record.open.delete(slip.id);
    record.addSlip(slip);
    return;
  }
  const ticket = priceTicket(shop, slip.basket, null, shift.date);
  const pays = payFor(chance, ticket.total);
  await finishSale(shop, shift, { name: 'sell', input: { ticket: slip.id, payments: pays.map((pay) => payInput(shop, pay)) }, ticket, pays, spec: slip.basket, slip });
}

export async function startLayaway(shop, shift) {
  const { chance, record } = shop;
  const spec = fillTicket(shop, chance.from(1, 3), { plain: true });
  const ticket = priceTicket(shop, spec, null, shift.date);
  if (ticket.total < 100 || ticket.lines.length === 0) return;
  const { short } = shortOfAside(shop, spec);
  const customer = chance.one([...record.customers.values()]);
  const deposit = { means: anyMeans(chance), amount: Math.max(1, Math.round(ticket.total * chance.one([0.1, 0.25, 0.5]))) };
  const input = { customer: customer.id, lines: spec.map(lineInput), pickUpBy: plus(shift.date, 30), deposit: payInput(shop, deposit) };
  if (short && shop.options.belowZero === 'Refuse') {
    await shop.mistake('a layaway of goods that are not there', 'startLayaway', input, /can be put aside/, atDrawer(shift));
    return;
  }
  const made = await shop.act('startLayaway', input, atDrawer(shift));
  if (!made) return;
  shop.same('layaway: what the till says', [ticket.total, ticket.total - deposit.amount], [cents(made.result.total), cents(made.result.left)]);
  const slip = { id: made.result.id, kind: 'Layaway', state: 'Open', heldOn: shift.date, heldBy: shift.id, customer: customer.id, basket: spec, total: ticket.total, pays: [], returns: [], place: shop.ids.store };
  record.slips.set(slip.id, slip);
  record.open.add(slip.id);
  addDeposit(shop, shift, slip, deposit, made.steps);
}

/** Goods already put aside for others cannot be put aside again. */
function shortOfAside(shop, spec) {
  const held = shop.record.putAside(shop.ids.store);
  const wanted = new Map();
  for (const line of spec) if (shop.record.items.get(line.item).tracked) wanted.set(line.item, (wanted.get(line.item) ?? 0) + line.qty * line.factor);
  return { short: [...wanted].some(([item, qty]) => Math.max(0, shop.record.onHand(item, shop.ids.store) - (held.get(item) ?? 0)) < qty) };
}

function addDeposit(shop, shift, slip, { means, amount }, steps, kind = 'Deposit') {
  const [step] = steps.filter((one) => one.contentType === 'payment' && one.op === 'create');
  shop.record.addPay(slip, { id: step.id, kind, means, amount, date: shift.date, shift: shift.id });
}

const heldFor = (slip) => sum(slip.pays, (pay) => (pay.kind === 'Deposit' ? pay.amount : 0));

export async function goOnWithLayaway(shop, shift) {
  const { chance } = shop;
  const slip = chance.one(waiting(shop, 'Layaway').filter((one) => one.pays.every((pay) => pay.date <= shift.date)));
  if (!slip) return;
  const left = slip.total - heldFor(slip);
  const roll = chance.next();
  if (roll < 0.4 && left > 100) {
    const deposit = { means: anyMeans(chance), amount: chance.from(1, left) };
    const made = await shop.act('addLayawayDeposit', { sale: slip.id, ...payInput(shop, deposit) }, atDrawer(shift));
    if (!made) return;
    shop.same('layaway: left after a deposit', left - deposit.amount, cents(made.result.left));
    addDeposit(shop, shift, slip, deposit, made.steps);
  } else if (roll < 0.8) await releaseLayaway(shop, shift, slip, left);
  else await cancelLayaway(shop, shift, slip);
}

async function releaseLayaway(shop, shift, slip, left) {
  const { chance, record } = shop;
  const customer = record.customers.get(slip.customer);
  const credit = left > 0 && chance.is(0.25) ? await creditFor(shop, customer, left) : { part: 0, isOver: false };
  const pays = payFor(chance, left, credit.part);
  const ticket = priceTicket(shop, slip.basket, null, shift.date);
  const input = { sale: slip.id, payments: pays.map((pay) => payInput(shop, pay)), ...(credit.isOver && { approvedBy: shop.staff(SUPERVISOR) }) };
  await finishSale(shop, shift, { name: 'releaseLayaway', input, ticket, pays, customer: slip.customer, spec: slip.basket, slip });
}

async function cancelLayaway(shop, shift, slip) {
  const { record } = shop;
  const held = heldFor(slip);
  const made = await shop.act('cancelLayaway', { sale: slip.id, reason: 'Changed their mind', approvedBy: shop.staff(SUPERVISOR), refunds: [payInput(shop, { means: 'Cash' })] }, atDrawer(shift));
  if (!made) return;
  shop.same('layaway: given back', held, cents(made.result.refunded));
  for (const { pay, left } of record.refundable(slip)) {
    pay.refunded = pay.amount;
    record.addPay(slip, { kind: 'DepositReturn', means: 'Cash', amount: left, date: shift.date, shift: shift.id, of: pay.id });
  }
  Object.assign(slip, { state: 'Cancelled', date: slip.heldOn });
  record.open.delete(slip.id);
  record.addSlip(slip);
}

// --- Later

/** Money for an account: it goes to the sale that is due first. Half of it is taken on the screen that shows every part of the business. */
export async function collect(shop, shift, { customer: wanted, whole = false } = {}) {
  const { chance, record } = shop;
  const owing = wanted ? [wanted] : [...record.customers.keys()].filter((id) => record.owedBy(id) > 0);
  const customer = owing.length > 0 && chance.one(owing);
  if (!customer) return;
  const rows = record.accountsOf(customer).filter((row) => row.owed > 0);
  if (shift.isLate && rows.some(({ slip }) => slip.date > shift.date)) return;
  const owed = sum(rows, (row) => row.owed);
  if (owed <= 0) return;
  const amount = whole || chance.is(0.4) ? owed : chance.is(0.3) ? rows[0].owed : chance.from(1, owed);
  const means = anyMeans(chance);
  const over = means === 'Cash' ? chance.from(0, 500) * 100 : 0;
  const input = { customer, ...payInput(shop, { means, amount, ...(means === 'Cash' && { tendered: amount + over }) }) };
  const name = chance.is(0.5) && !shift.isLate ? 'collectOwed' : 'collect';
  if (chance.is(0.1)) await shop.mistake('more money than is owed', name, { ...input, amount: pesos(owed + 1) }, /is owed/, atDrawer(shift));
  const chosen = new Set(rows.map(({ slip }) => slip.id));
  let [parts, others] = [0, 0];
  const onSaved = async ({ result, steps }) => {
    payOff(shop, shift, record.accountsOf(customer).filter((row) => row.owed > 0 && chosen.has(row.slip.id)), means, cents(result.amount), steps);
    parts++;
    if (result.rest > 0 && chance.is(0.3)) others += await comeBetween(shop, shift, customer, chosen);
  };
  try {
    const result = await shop.payInParts(name, input, onSaved, atDrawer(shift));
    if (others === 0) shop.same('collect: what was taken, given back and left', [amount, over, owed - amount], [result.amount, result.change, result.left].map(cents), { input });
    else shop.same('collect: what was taken and given back', [amount, over], [result.amount, result.change].map(cents), { input });
    shop.same('collect: how many sales it says it paid', rows.length >= 1 && others === 0 ? paidBy(rows, amount) : result.paid.length, result.paid.length, { input });
  } catch (error) {
    // Somebody else paid a part of it meanwhile, so the rest is more than what is owed.
    if (others > 0 && /is owed|Nothing is/.test(error.message)) shop.count('a payment stopped half way');
    else shop.differs(`${name} refused: ${error.message.replace(/[0-9][0-9,.]*/g, '#')}`, `${error.name}: ${error.message}`, { input, parts, stack: error.stack?.slice(0, 1200) });
  }
  if (parts > 1) shop.count('payments in parts');
}

/** How many of these accounts an amount reaches, the first due first. */
function paidBy(rows, amount) {
  let [left, count] = [amount, 0];
  for (const { owed } of rows) if (left > 0) [left, count] = [left - owed, count + 1];
  return count;
}

/** Between two parts of a payment another till sells to the same customer or takes money for one of the sales that wait for the next part. */
async function comeBetween(shop, shift, customer, chosen) {
  const { chance, record } = shop;
  if (chance.is(0.5)) {
    await sellOne(shop, shift, { count: 2, customer: record.customers.get(customer), onAccount: true });
    return 1;
  }
  const row = chance.one(record.accountsOf(customer).filter(({ slip, owed }) => owed > 0 && chosen.has(slip.id)));
  if (!row) return 0;
  const amount = chance.is(0.5) ? row.owed : chance.from(1, row.owed);
  const made = await shop.act('collect', { sale: row.slip.id, ...payInput(shop, { means: 'Cash', amount }) }, atDrawer(shift));
  if (made) payOff(shop, shift, [row], 'Cash', amount, made.steps);
  return 1;
}

/** Somebody who buys every day and pays once a month. */
export async function payTheMonth(shop, shift) {
  const { chance, record } = shop;
  const room = ({ id, limit }) => limit - record.owedBy(id);
  const customer = [...record.customers.values()].sort((a, b) => room(b) - room(a))[0];
  const wanted = chance.from(24, 60);
  const isEnough = () => record.accountsOf(customer.id).filter((row) => row.owed > 0).length >= wanted;
  for (let tries = 0; tries < wanted * 2 && !isEnough(); tries++) await sellOne(shop, shift, { count: 1, customer, onAccount: true });
  await collect(shop, shift, { customer: customer.id, whole: chance.is(0.7) });
}

function payOff(shop, shift, rows, means, amount, steps) {
  const { record } = shop;
  const made = steps.filter((step) => step.contentType === 'payment' && step.op === 'create');
  let left = amount;
  const own = [];
  for (const { slip, owed } of rows) {
    const part = Math.min(left, owed);
    if (part <= 0) break;
    left -= part;
    own.push([slip.id, part]);
    record.addPay(slip, { id: made[own.length - 1]?.id, kind: 'Payment', means, amount: part, date: shift.date, shift: shift.id, isLater: true });
    slip.account.push({ date: shift.date, amount: 0 - part });
  }
  shop.same('collect: which sales it pays', own, made.map(({ data }) => [data.Sale, cents(data.Amount)]));
}

const COUNTS = new Set(['Sale', 'Layaway']);

/** A sale that can still take goods back, a new one or one of any month. */
export function soldBefore(shop, shift, { old = false } = {}) {
  const { chance, record } = shop;
  for (let i = 0; i < 40; i++) {
    const day = old ? chance.one([...record.slipsOn.keys()].filter((one) => one <= shift.date)) : plus(shift.date, -chance.from(0, 9));
    const ids = record.slipsOn.get(day);
    const slip = ids && record.slips.get(chance.one(ids));
    if (slip && COUNTS.has(slip.kind) && slip.state === 'Completed' && slip.pays.every((pay) => pay.date <= shift.date)) return slip;
  }
  return null;
}

export async function returnGoods(shop, shift, slip) {
  const { chance, record } = shop;
  if (!slip) return null;
  const canGo = slip.lines.filter((line) => line.back < line.qty);
  const whole = chance.is(0.35);
  const chosen = (whole ? canGo : chance.some(canGo, chance.from(1, canGo.length))).map((line) => {
    const left = line.qty - line.back;
    const qty = whole || chance.is(0.4) ? left : left % 1000 === 0 && left > 1000 ? chance.from(1, left / 1000 - 1) * 1000 : left > 20 && left % 1000 !== 0 ? chance.from(1, left - 1) : left;
    return { line, qty, isDamaged: chance.is(0.15) };
  });
  const means = chance.is(0.75) ? 'Cash' : 'EWallet';
  const input = {
    sale: slip.id, reason: 'Not what they wanted', approvedBy: shop.staff(SUPERVISOR), refunds: [payInput(shop, { means })],
    lines: whole && chosen.every((one) => !one.isDamaged) && chance.is(0.5) ? 'all' : chosen.map(({ line, qty, isDamaged }) => ({ line: line.id, qty: units(qty), damaged: isDamaged })),
  };
  const made = await shop.act('returnGoods', input, atDrawer(shift));
  if (!made) return null;
  const back = record.giveBack(slip, made.result.id, { date: shift.date, shift: shift.id, cashier: shift.user, clock: clockOf(shop), lines: chosen, refunds: [{ means }], reason: input.reason });
  shop.same('return: what the till says', [0 - back.total, back.refunded, back.offAccount], [cents(made.result.total), cents(made.result.refunded), cents(made.result.offAccount)], { input });
  shop.same('return: payments', back.pays.map((pay) => [pay.means, pay.amount]), made.steps.filter((step) => step.contentType === 'payment' && step.op === 'create').map(({ data }) => [data.MethodKind, cents(data.Amount)]), { input });
  back.number = (await shop.entry(back.id)).Number;
  made.steps.filter((step) => step.contentType === 'saleLine').forEach((step, i) => { back.lines[i].id = step.id; });
  await checkLines(shop, back);
  return back;
}

/** Only while every shift of the sale is open, and by somebody else than the cashier. */
export async function voidSale(shop, shift, wanted) {
  const { chance, record } = shop;
  const today = (record.slipsOn.get(shift.date) ?? []).map((id) => record.slips.get(id));
  const slip = wanted ?? chance.one(today.filter((one) => one.shift === shift.id && canVoid(record, one)));
  if (!slip) return null;
  const made = await shop.act('voidSale', { sale: slip.id, reason: 'Rung up wrong', voidedBy: shop.staff(SUPERVISOR) }, { user: SUPERVISOR });
  if (made) record.undo(slip);
  return made && slip;
}

const canVoid = (record, slip) => COUNTS.has(slip.kind) && slip.state === 'Completed' && slip.returns.length === 0 && slip.pays.every((pay) => record.shifts.get(pay.shift).isOpen);

// --- Shifts

export async function openShift(shop, { user, drawer, date = shop.today }) {
  const { record, chance } = shop;
  const opening = chance.from(10, 40) * 10000 + chance.one([0, 25, 1350]);
  const isLate = date < shop.today;
  const input = { drawer, cashier: shop.staff(user), openingCash: pesos(opening), businessDate: date, ...(isLate && { approvedBy: shop.staff(SUPERVISOR), reason: 'Written on paper' }) };
  const made = await shop.act(isLate ? 'openLateShift' : 'openShift', input, { user });
  if (!made) return null;
  const shift = { id: made.result.id, user, drawer, date, opening, isOpen: true, isLate, pays: [], outs: [], order: record.shifts.size };
  record.shifts.set(shift.id, shift);
  if (!record.shiftsOn.has(date)) record.shiftsOn.set(date, []);
  record.shiftsOn.get(date).push(shift.id);
  return shift;
}

export async function closeShift(shop, shift) {
  const { record, chance } = shop;
  const own = record.drawer(shift);
  const off = chance.is(0.25) ? chance.from(-5000, 5000) : 0;
  const counted = Math.max(0, own.cash + off);
  const input = { shift: shift.id, counted: { cash: pesos(counted), card: pesos(own.card), cheque: pesos(own.cheque), other: pesos(own.other) } };
  const isOff = counted !== own.cash;
  if (isOff && chance.is(0.2)) await shop.mistake('a drawer that is over or short without a note', 'closeShift', input, /Count again, or write a note/, atDrawer(shift));
  const isEven = [own.card, own.cheque, own.other].every((amount) => amount >= 0);
  const made = await shop.act('closeShift', { ...input, counted: isEven ? input.counted : { cash: pesos(counted) }, ...((isOff || !isEven) && { note: 'Counted twice' }) }, atDrawer(shift));
  if (!made) return;
  const { expected } = made.result;
  shop.same('shift: what should be there', [own.cash, own.card, own.cheque, own.other, counted - own.cash], [expected.cash, expected.card, expected.cheque, expected.other, made.result.overShort].map(cents), { shift: shift.id });
  record.closeDrawer(shift, counted);
}

export const freeCashier = (record) => CASHIERS.find((user) => ![...record.shifts.values()].some((shift) => shift.isOpen && shift.user === user));
export const isSameMonth = (a, b) => monthOf(a) === monthOf(b);
