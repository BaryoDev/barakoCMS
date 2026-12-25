// What is owed to suppliers. Bills are deliveries and what projects bought on account. Returns are taken off the oldest bill, and so is a payment unless
// it names its bill.
import { costsOnAccount, payableByHand } from '../construction/on-account.mjs';
import { ZERO, byId, cmp, dec, listAll, sumOf } from './commands/common.mjs';
import { receiptTotals } from './receipt-totals.mjs';

/** One bill for each cost of a project on account, less what was taken back of it. */
function costBills(costs) {
  const bills = new Map();
  for (const row of costs.filter(({ id, of }) => id === of)) {
    bills.set(row.id, {
      id: row.id, createdAt: row.at, isCost: true, What: row.what, Party: row.party, Project: row.project, Supplier: row.supplier, BusinessDate: row.date, DueDate: row.due, Number: '', SupplierInvoice: row.reference, total: ZERO,
    });
  }
  for (const row of costs) bills.get(row.of).total = bills.get(row.of).total.add(row.amount);
  return [...bills.values()];
}

const handBill = (row) => ({ id: row.id, createdAt: row.at, isByHand: true, What: row.what, Party: '', Supplier: '', BusinessDate: row.date, DueDate: row.date, Number: '', SupplierInvoice: '', total: row.amount });

/**
 * The bills of one supplier, or of all, as they stood at the end of `date`. Amounts are exact decimals. With all of them comes what names no supplier, under '':
 * costs of earlier editions, and in a business with projects what was written to accounts payable in the books by hand.
 */
export async function supplierBills(store, { supplier, date = '9999-12-31' } = {}) {
  const where = supplier ? { Supplier: supplier } : {};
  const [receipts, totals, payments, costs, byHand] = await Promise.all([
    listAll(store, 'receipt', { where }), receiptTotals(store, supplier), listAll(store, 'supplierPayment', { where, state: 'Posted' }), costsOnAccount(store, { supplier, date }), supplier ? [] : payableByHand(store, date),
  ]);
  const upTo = (rows) => rows.filter((row) => row.BusinessDate <= date);
  const deliveries = upTo(receipts).filter((row) => row.Kind === 'Receipt').map((row) => ({ ...row, total: totals.get(row.id) ?? ZERO }));
  const written = byHand.filter((row) => row.amount.cmp(0) > 0).map(handBill);
  const rows = [...deliveries, ...costBills(costs), ...written].map((row) => ({ ...row, paid: ZERO, balance: row.total }));
  rows.sort((a, b) => cmp(a.DueDate, b.DueDate) || cmp(!a.Number, !b.Number) || cmp(a.Number, b.Number) || cmp(a.createdAt, b.createdAt));
  const bills = byId(rows);

  const loose = new Map();
  for (const row of upTo(receipts).filter((entry) => entry.Kind === 'Return')) add(loose, row.Supplier, (totals.get(row.id) ?? ZERO).neg());
  for (const payment of upTo(payments)) {
    const left = pay(bills.get(payment.Receipt ?? payment.Cost), dec(payment.Amount));
    if (!left.isZero()) add(loose, payment.Supplier, left);
  }
  for (const row of byHand) if (row.amount.cmp(0) < 0) add(loose, '', row.amount.neg());
  for (const row of rows) loose.set(row.Supplier, pay(row, loose.get(row.Supplier) ?? ZERO));
  const ahead = [...loose].filter(([, amount]) => !amount.isZero()).map(([id, amount]) => ({ supplier: id, amount }));
  return { rows, ahead };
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
