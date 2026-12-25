// What a shop owes, is owed and has in stock, counted from every entry there is, to compare the reports with.
import assert from 'node:assert/strict';
import * as till from '../web/parts/pos/reports.mjs';
import * as stock from '../web/parts/inventory/reports.mjs';
import { onHand } from '../web/parts/inventory/ledger.mjs';
import { owedAccounts } from '../web/parts/shared/owed.mjs';
import { cents } from './old-business.mjs';

const add = (map, key, amount) => map.set(key, (map.get(key) ?? 0) + cents(amount));
const open = (map) => Object.fromEntries([...map].filter(([, amount]) => amount !== 0).sort(([a], [b]) => (a < b ? -1 : 1)));

/** What customers owe, what is owed to suppliers and what each level holds, counted from every entry there is. */
export function plainCount(entries, date) {
  const upTo = (type) => entries.filter((entry) => entry.type === type && entry.data.BusinessDate <= date);
  const saleOf = new Map(upTo('sale').map((entry) => [entry.id, entry]));
  const [owed, payable, qty, value] = [new Map(), new Map(), new Map(), new Map()];
  for (const { data: { Sale, Kind, MethodKind, Amount, Customer, Seq }, state } of upTo('payment')) {
    if (state !== 'Posted' || !['Completed', 'Returned'].includes(saleOf.get(Sale)?.state)) continue;
    if (Kind === 'OnAccount') add(owed, Customer, Amount);
    else if (MethodKind === 'OnCredit' || Seq > saleOf.get(Sale).data.Tenders) add(owed, Customer, -Amount);
  }
  for (const { data } of upTo('receiptLine')) add(payable, data.Supplier, data.LineTotal);
  for (const { data, state } of upTo('supplierPayment')) if (state === 'Posted') add(payable, data.Supplier, -data.Amount);
  for (const type of ['saleLine', 'receiptLine', 'stockMove']) for (const { data } of upTo(type)) { add(qty, data.Level, data.StockQty); add(value, data.Level, data.StockValue); }
  return { owed: open(owed), payable: open(payable), qty: open(qty), value: open(value) };
}

/** The same as the reports of a store say it. */
export async function shown(store, ctx, date) {
  const [accounts, payables, levels, everywhere] = [await till.receivables(store, { date }, ctx), await stock.payables(store, { date }, ctx), await onHand(store, { date }), await owedAccounts(store, { date }, ctx)];
  const sums = (rows) => { const map = new Map(); for (const [key, amount] of rows) add(map, key, amount); return open(map); };
  const owed = sums(accounts.rows.map(({ customer, total }) => [customer, total]));
  assert.deepEqual(sums(everywhere.rows.map(({ id, owed: amount }) => [id, amount])), owed);
  assert.equal(cents(accounts.totals.total), Object.values(owed).reduce((sum, amount) => sum + amount, 0));
  return { owed, payable: sums(payables.rows.map(({ supplier, total }) => [supplier, total])), qty: sums(levels.map((row) => [row.level.id, row.qty.toNumber()])), value: sums(levels.map((row) => [row.level.id, row.value.toNumber()])) };
}
