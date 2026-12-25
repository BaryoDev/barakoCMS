// The figures every list and report should show, added up from the shop's own record.
import { daysFrom, monthOf, partOf, plus, sum } from './numbers.mjs';
import { BY_LAW, PAID_BACK, isMoney, signed } from './record.mjs';

const COUNTED = new Set(['Completed', 'Returned']);
export const isCounted = (slip) => COUNTED.has(slip.state);
const AGES = ['notDue', 'days30', 'days60', 'days90', 'over90'];

const ageOf = (due, date) => {
  const late = daysFrom(due, date);
  return late <= 0 ? 'notDue' : AGES[Math.min(4, Math.ceil(late / 30))];
};

/** rows: [{ due, amount }] by how long they are due, and all together. */
export function aged(rows, date) {
  const sums = Object.fromEntries([...AGES, 'total'].map((age) => [age, 0]));
  for (const { due, amount } of rows) {
    sums[due ? ageOf(due, date) : 'notDue'] += amount;
    sums.total += amount;
  }
  return sums;
}

// --- Customers

export function receivables(record, date) {
  const rows = [...record.onAccount.keys()].map((customer) => ({ customer, open: record.accountsOf(customer, date) })).filter(({ open }) => open.length > 0);
  const own = (list) => aged(list.map(({ slip, owed }) => ({ due: slip.due, amount: owed })), date);
  return {
    rows: Object.fromEntries(rows.map(({ customer, open }) => [customer, {
      ...own(open), sales: Object.fromEntries(open.map(({ slip, owed }) => [slip.id, { goods: record.goodsOf(slip, date), paid: record.goodsOf(slip, date) - owed, owed, due: slip.due }])),
    }])), totals: own(rows.flatMap(({ open }) => open)),
  };
}

/** Everything between the shop and one customer on account: opening, each entry in order of its day, closing. */
export function statement(record, customer, from, to) {
  const all = (record.onAccount.get(customer) ?? []).flatMap((id) => record.slips.get(id).account ?? []);
  const inside = all.filter((entry) => entry.date >= from && entry.date <= to);
  const opening = sum(all.filter((entry) => entry.date < from), (entry) => entry.amount);
  return { opening, days: byDay(inside, opening), closing: opening + sum(inside, (entry) => entry.amount) };
}

/** For each day how many entries, what they come to, and what is owed after them. */
export function byDay(entries, opening) {
  let balance = opening;
  return Object.fromEntries([...Map.groupBy(entries, (entry) => entry.date)].sort().map(([day, list]) => {
    const amount = sum(list, (entry) => entry.amount);
    balance += amount;
    return [day, [list.length, amount, balance]];
  }));
}

// --- Sales

export function figures(lines) {
  const [total, vat, cost] = ['total', 'vat', 'cost'].map((key) => sum(lines, ({ line }) => (key === 'cost' ? line.cost : line.amounts[key])));
  return {
    sold: sum(lines.filter(({ line }) => !line.of), ({ line }) => line.amounts.total), returned: 0 - sum(lines.filter(({ line }) => line.of), ({ line }) => line.amounts.total),
    discount: sum(lines, ({ line }) => line.amounts.discount), total, vat, net: total - vat, cost, profit: total - vat - cost, margin: total === vat ? null : partOf(total - vat - cost, 10000, total - vat),
  };
}

export function vatOf(lines) {
  const [byLaw, own] = [true, false].map((law) => sum(lines.filter(({ line }) => BY_LAW.has(line.discountKind) === law), ({ line }) => line.amounts.discount));
  const [total, vat] = [sum(lines, ({ line }) => line.amounts.total), sum(lines, ({ line }) => line.amounts.vat)];
  const vatable = sum(lines.filter(({ line }) => line.vatRate > 0), ({ line }) => line.amounts.total - line.amounts.vat - line.amounts.exempt);
  return { vatable, vat, zeroRated: 0, exempt: total - vat - vatable, lessVat: sum(lines, ({ line }) => line.amounts.lessVat), statutoryDiscount: byLaw, otherDiscount: own, total };
}

export const linesOf = (slips) => slips.filter(isCounted).flatMap((slip) => slip.lines.map((line) => ({ slip, line })));

function visits(lines) {
  const sales = [...new Set(lines.map(({ slip }) => slip))].filter((slip) => slip.kind !== 'Return');
  return { sales: sales.length, customers: new Set(sales.map((slip) => slip.customer ?? slip.id)).size };
}

export const grouped = (lines, keyOf, more = () => ({})) => Object.fromEntries([...Map.groupBy(lines, keyOf)].map(([key, list]) => [key, { ...visits(list), ...figures(list), ...more(list) }]));
export const salesFigures = (lines) => ({ ...visits(lines), ...figures(lines) });
export const piecesOf = (list) => ({ qty: sum(list, ({ line }) => line.qty * line.factor) });

export function byWay(pays, keyOf, isAmountAlone = false) {
  return Object.fromEntries([...Map.groupBy(pays, ({ pay }) => keyOf(pay))].map(([key, list]) => {
    const back = sum(list.filter(({ pay }) => PAID_BACK.has(pay.kind)), ({ pay }) => pay.amount);
    const taken = sum(list, ({ pay }) => pay.amount) - back;
    return [key, isAmountAlone ? [list.length, taken + back] : [list.length, taken, back, taken - back]];
  }));
}

export function shiftFigures(record, shift) {
  const own = record.drawer(shift);
  return { opening: shift.opening, cashIn: own.cashIn, cashOut: own.cashOut, takenOut: own.takenOut, expected: own.cash, counted: shift.isOpen ? null : shift.counted, overShort: shift.isOpen ? null : shift.counted - own.cash };
}

export function day(record, date) {
  const slips = record.slipsIn(date, date);
  const lines = linesOf(slips);
  const pays = record.paysIn(date, date);
  const shifts = (record.shiftsOn.get(date) ?? []).map((id) => record.shifts.get(id));
  const waiting = [...record.open].map((id) => record.slips.get(id)).filter((slip) => slip.kind === 'Sale' && slip.heldOn === date);
  const deposits = (slip) => sum(slip.pays.filter((pay) => pay.kind === 'Deposit' && !pay.isVoid), (pay) => pay.amount);
  const amount = (wanted) => sum(pays.filter(({ pay }) => wanted(pay)), ({ pay }) => signed(pay));
  const all = shifts.map((shift) => shiftFigures(record, shift));
  const isDone = shifts.length > 0 && shifts.every((shift) => !shift.isOpen);
  return {
    counts: { ...visits(lines), returns: slips.filter((slip) => slip.kind === 'Return').length, voided: slips.filter((slip) => slip.state === 'Voided').length, parked: waiting.length },
    ...figures(lines), vatSummary: vatOf(lines), byMeans: byWay(pays, (pay) => pay.means), byKind: byWay(pays, (pay) => pay.kind, true), money: amount(isMoney),
    account: { added: amount((pay) => !isMoney(pay)), collected: amount((pay) => pay.isLater) }, deposits: { net: amount((pay) => ['Deposit', 'DepositReturn'].includes(pay.kind)), released: sum(slips.filter((slip) => slip.kind === 'Layaway' && isCounted(slip)), deposits) },
    drawers: Object.fromEntries(shifts.map((shift, i) => [shift.id, all[i]])), cash: together(shifts, all, isDone), check: 0,
  };
}

/** The money of some shifts: what came in, what went out and why. */
export function drawerMoney(shifts) {
  const pays = shifts.flatMap((shift) => shift.pays).filter(({ pay }) => !pay.isVoid);
  const outs = shifts.flatMap((shift) => shift.outs).filter((out) => !out.isVoid);
  const cash = byWay(pays.filter(({ pay }) => pay.means === 'Cash'), () => 'all').all ?? [0, 0, 0, 0];
  const kind = (wanted) => sum(pays.filter(({ pay }) => pay.kind === wanted), ({ pay }) => pay.amount);
  return {
    openingCash: sum(shifts, (shift) => shift.opening), cashIn: cash[1], cashOut: cash[2], takenOutCash: sum(outs.filter((out) => !out.isCheque), (out) => out.amount), refunds: kind('Refund'), deposits: { taken: kind('Deposit'), used: 0, returned: kind('DepositReturn') },
    takenOut: sum(outs, (out) => out.amount), byMeans: byWay(pays, (pay) => pay.means), byKind: byWay(pays, (pay) => pay.kind, true),
  };
}

/** What one shift leaves in a drawer is the start of the next one there, so only the first opening counts. */
function together(shifts, all, isDone) {
  const drawers = [...Map.groupBy(shifts.map((shift, i) => ({ shift, own: all[i] })), ({ shift }) => shift.drawer).values()];
  const handovers = drawers.flatMap((list) => list.slice(1).map(({ own, shift }, i) => ({ at: shift.order, row: [list[i].own.counted, own.opening, own.opening - list[i].own.counted] }))).sort((a, b) => a.at - b.at).map(({ row }) => row);
  const changes = handovers.map(([, , change]) => change);
  const add = (key) => sum(all, (one) => one[key]);
  const expectedCash = sum(drawers, (list) => list[0].own.opening) + add('cashIn') - add('cashOut') - add('takenOut') + sum(changes);
  const countedCash = isDone ? sum(drawers, (list) => list.at(-1).own.counted) : null;
  return {
    ...drawerMoney(shifts), openingCash: sum(drawers, (list) => list[0].own.opening), handovers, handedOver: sum(handovers, ([counted, opened]) => Math.min(counted, opened)), addedBetween: sum(changes.filter((change) => change > 0)), takenBetween: 0 - sum(changes.filter((change) => change < 0)),
    expectedCash, countedCash, overShort: isDone ? countedCash - expectedCash : null,
  };
}

/** What the page of a day at the till shows of any set of its lines. */
export function dayRow(lines) {
  const { lessVat, statutoryDiscount, otherDiscount, total } = vatOf(lines);
  const less = lessVat + statutoryDiscount + otherDiscount;
  return { ...figures(lines), gross: total + less, less, sales: visits(lines).sales, items: itemsOf(lines), noCost: lines.some(({ line }) => line.cost === 0) };
}

export const itemsOf = (lines) => sum(lines, ({ line }) => (line.unitName === 'kilo' ? Math.sign(line.qty) * 1000 : line.qty));

/** What was paid for the sales that count, by way of paying. A deposit counts as money of its way when it came on one of these days too, and what an account is paid later does not. */
export function paidAtOnce(slips, from, to) {
  const pays = slips.filter(isCounted).flatMap((slip) => slip.pays.filter((pay) => !pay.isLater && !pay.isVoid && pay.date >= from && pay.date <= to).map((pay) => ({ pay })));
  return Object.fromEntries([...Map.groupBy(pays, ({ pay }) => pay.means)].map(([means, list]) => [means, sum(list, ({ pay }) => signed(pay))]));
}

// --- Goods

const isThere = ({ qty, value }) => qty !== 0 || value !== 0;

export function stock(record, date) {
  const held = date ? record.stockAt(date) : record.levels;
  return Object.fromEntries([...held].filter(([, one]) => isThere(one)).map(([key, { qty, value, average }]) => [key, { qty, value, average: qty > 0 ? partOf(value, 100000, qty) : date ? 0 : average }]));
}

export function stockByCategory(record, date) {
  const sums = {};
  for (const [key, { value }] of record.stockAt(date)) {
    const { category } = record.items.get(key.split('|')[0]);
    sums[category] = (sums[category] ?? 0) + value;
  }
  return Object.fromEntries(Object.entries(sums).filter(([, value]) => value !== 0));
}

const IN_OUT = { Receipt: 'bought', SupplierReturn: 'bought', Sale: 'sold', SaleReturn: 'sold', SaleVoid: 'sold' };

export function movement(record, from, to) {
  const rows = new Map();
  for (const move of record.moves) {
    if (move.date > to) continue;
    if (!rows.has(move.item)) rows.set(move.item, { start: 0, bought: 0, sold: 0, other: 0, end: 0, value: 0, moves: 0 });
    const row = rows.get(move.item);
    row.end += move.qty;
    row.value += move.value;
    if (move.date < from) row.start += move.qty;
    else {
      const part = IN_OUT[move.kind] ?? 'other';
      row[part] += part === 'sold' ? 0 - move.qty : move.qty;
      row.moves++;
    }
  }
  return Object.fromEntries([...rows].filter(([, row]) => row.moves > 0 || row.end !== 0));
}

export function card(record, level, from, to) {
  const own = record.moves.filter((move) => move.level === level);
  const before = own.filter((move) => move.date < from);
  const inside = own.filter((move) => move.date >= from && move.date <= to);
  const opening = [sum(before, (move) => move.qty), sum(before, (move) => move.value)];
  return { opening, rows: inside.map((move) => [move.date, move.kind, move.qty, move.value, move.fix, move.after, move.valueAfter]), closing: [opening[0] + sum(inside, (move) => move.qty), opening[1] + sum(inside, (move) => move.value)] };
}

// --- Suppliers

export function payables(record, date) {
  const rows = [...record.suppliers.keys()].map((supplier) => ({ supplier, ...record.billsAt(supplier, date) })).filter(({ bills, ahead }) => ahead !== 0 || bills.some((bill) => bill.left !== 0));
  const own = (list) => aged(list.flatMap(({ bills, ahead }) => [...bills.map(({ receipt, left }) => ({ due: receipt.due, amount: left })), { amount: 0 - ahead }]), date);
  return {
    rows: Object.fromEntries(rows.map((row) => [row.supplier, { ...own([row]), bills: Object.fromEntries(row.bills.filter((bill) => bill.left !== 0).map(({ receipt, left }) => [receipt.id, { total: receipt.total, paid: receipt.total - left, balance: left, due: receipt.due }])) }])), totals: own(rows),
  };
}

export function supplierStatement(record, supplier, from, to) {
  const all = [...(record.bills.get(supplier) ?? []).map((id) => record.receipts.get(id)).map(({ date, total }) => ({ date, amount: total })), ...record.paysTo(supplier).map(({ date, amount }) => ({ date, amount: 0 - amount }))];
  const inside = all.filter((entry) => entry.date >= from && entry.date <= to);
  const opening = sum(all.filter((entry) => entry.date < from), (entry) => entry.amount);
  return { opening, days: byDay(inside, opening), closing: opening + sum(inside, (entry) => entry.amount) };
}

export function purchases(record, from, to, keyOf, withPieces = false) {
  const lines = [...record.receipts.values()].filter((receipt) => receipt.date >= from && receipt.date <= to).flatMap((receipt) => receipt.lines.map((line) => ({ receipt, line })));
  const row = (list) => {
    const [total, vat] = [sum(list, ({ line }) => line.total), sum(list, ({ line }) => line.vat)];
    const received = sum(list.filter(({ receipt }) => receipt.kind === 'Receipt'), ({ line }) => line.total);
    return { received, returned: received - total, inputVat: vat, net: total - vat, total };
  };
  return { rows: Object.fromEntries([...Map.groupBy(lines, keyOf)].map(([key, list]) => [key, { ...row(list), ...(withPieces ? { qty: sum(list, ({ line }) => line.qty * line.factor) } : { deliveries: new Set(list.filter(({ receipt }) => receipt.kind === 'Receipt').map(({ receipt }) => receipt.id)).size }) }])), total: row(lines) };
}

export const orders = (record) => Object.fromEntries([...record.orders.values()].filter((order) => order.state === 'Approved').map((order) => [order.id, {
  total: sum(order.lines, (line) => partOf(line.qty, line.cost, 100000)), lines: Object.fromEntries(order.lines.map((line) => [line.id, [line.received, Math.max(0, line.qty - line.received)]])),
}]));

/** What is still to come of each item, in pieces. */
export function comingOf(record) {
  const coming = new Map();
  for (const order of record.orders.values()) if (order.state === 'Approved') for (const line of order.lines) coming.set(line.item, (coming.get(line.item) ?? 0) + Math.max(0, line.qty - line.received) * line.factor);
  return coming;
}

/** Items at or below what the shop wants to have, with what is to come and what one cost the last time. */
export function toOrder(record) {
  const [coming, held, last] = [comingOf(record), new Map(), new Map()];
  for (const level of record.levels.values()) held.set(level.item, (held.get(level.item) ?? 0) + level.qty);
  for (const receipt of record.receipts.values()) if (receipt.kind === 'Receipt') for (const line of receipt.lines) last.set(line.item, partOf(line.total, 100000, line.qty * line.factor));
  const rows = [...record.items.values()].filter((item) => item.reorderAt).map((item) => ({ item, qty: held.get(item.id) ?? 0, onOrder: coming.get(item.id) ?? 0 })).filter(({ item, qty, onOrder }) => qty + onOrder <= item.reorderAt);
  return Object.fromEntries(rows.map(({ item, qty, onOrder }) => [item.id, { qty, onOrder, expected: qty + onOrder, suggested: 2 * item.reorderAt - qty - onOrder, lastCost: last.get(item.id) ?? item.cost }]));
}

// --- Books

const KIND = { 1: 'assets', 2: 'liabilities', 3: 'equity' };

export function trial(record, from, to) {
  const [before, moved] = [from ? record.balances({ to: plus(from, -1) }) : {}, record.balances({ from: from ?? '0000-01-01', to })];
  const rows = [...new Set([...Object.keys(before), ...Object.keys(moved)])].map((code) => [code, { opening: before[code] ?? 0, moved: moved[code] ?? 0, balance: (before[code] ?? 0) + (moved[code] ?? 0) }]);
  return Object.fromEntries(rows.sort());
}

/** Closing entries stay out of what was earned. */
export function income(record, from, to) {
  const sums = { ...record.balances({ from, to }) };
  for (const { year, amounts } of record.closings) if (`${year}-12-31` >= from && `${year}-12-31` <= to) for (const [account, amount] of Object.entries(amounts)) sums[account] = (sums[account] ?? 0) - amount;
  const rows = Object.entries(sums).filter(([code, amount]) => code >= '4' && amount !== 0);
  const [earned, spent] = [rows.filter(([code]) => code < '5'), rows.filter(([code]) => code >= '5')];
  return { rows: Object.fromEntries([...earned.map(([code, amount]) => [code, 0 - amount]), ...spent].sort()), income: 0 - sum(earned, ([, amount]) => amount), expenses: sum(spent, ([, amount]) => amount), netIncome: 0 - sum(rows, ([, amount]) => amount) };
}

export function sheet(record, to) {
  const held = record.balances({ to });
  const part = { assets: 0, liabilities: 0, equity: 0, currentEarnings: 0 };
  for (const [code, amount] of Object.entries(held)) part[KIND[code[0]] ?? 'currentEarnings'] += code[0] === '1' ? amount : 0 - amount;
  return { ...part, balanced: true };
}

/** The days whose sales and goods are not in the books as they are now, with what is missing. */
export function daysToPost(record, from, to) {
  const rows = [...record.wanted.keys()].filter((date) => date >= from && date <= to).sort().map((date) => [date, record.closed.has(monthOf(date)), ...['Till', 'Stock'].map((part) => sum(Object.values(record.unposted(date, part)).filter((amount) => amount > 0)))]);
  return Object.fromEntries(rows.filter(([, , till, stock]) => till + stock > 0).map(([date, closed, till, stock]) => [date, [closed, [till > 0 && 'Till', stock > 0 && 'Stock'].filter(Boolean), till + stock]]));
}
