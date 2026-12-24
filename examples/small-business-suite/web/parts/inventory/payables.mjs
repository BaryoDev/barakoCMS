// What is owed to suppliers. Bills are deliveries, returns are taken off the oldest bill, and so is a payment unless it names its delivery.
import { ZERO, byId, cmp, dec, listAll, sumOf } from './commands/common.mjs';

/** The bills of one supplier, or of all, as they stood at the end of `date`. Amounts are exact decimals. */
export async function supplierBills(store, { supplier, date = '9999-12-31' } = {}) {
  const where = supplier ? { Supplier: supplier } : {};
  const [receipts, lines, payments] = await Promise.all([listAll(store, 'receipt', { where }), listAll(store, 'receiptLine', { where }), listAll(store, 'supplierPayment', { where, state: 'Posted' })]);
  const upTo = (rows) => rows.filter((row) => row.BusinessDate <= date);
  const totals = new Map();
  for (const line of upTo(lines)) totals.set(line.Receipt, (totals.get(line.Receipt) ?? ZERO).add(line.LineTotal));
  const rows = upTo(receipts).filter((row) => row.Kind === 'Receipt').map((row) => ({ ...row, total: totals.get(row.id) ?? ZERO, paid: ZERO, balance: totals.get(row.id) ?? ZERO }));
  rows.sort((a, b) => cmp(a.DueDate, b.DueDate) || cmp(a.Number, b.Number));
  const bills = byId(rows);

  const loose = new Map();
  for (const row of upTo(receipts).filter((entry) => entry.Kind === 'Return')) add(loose, row.Supplier, (totals.get(row.id) ?? ZERO).neg());
  for (const payment of upTo(payments)) {
    const left = pay(bills.get(payment.Receipt), dec(payment.Amount));
    if (!left.isZero()) add(loose, payment.Supplier, left);
  }
  for (const row of rows) loose.set(row.Supplier, pay(row, loose.get(row.Supplier) ?? ZERO));
  const ahead = [...loose].filter(([, amount]) => !amount.isZero()).map(([id, amount]) => ({ supplier: id, amount }));
  return { rows, ahead, capped: [receipts, lines, payments].some((list) => list.capped) };
}

const add = (map, key, amount) => map.set(key, (map.get(key) ?? ZERO).add(amount));

/** Takes as much of the money as the bill needs and gives back the rest. */
function pay(bill, money) {
  if (!bill) return money;
  const used = money.cmp(bill.balance) < 0 ? money : bill.balance;
  bill.paid = bill.paid.add(used);
  bill.balance = bill.balance.sub(used);
  return money.sub(used);
}

export const balanceDue = ({ rows, ahead }) => sumOf(rows, 'balance').sub(sumOf(ahead, 'amount'));
