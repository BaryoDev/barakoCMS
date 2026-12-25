// Whether the cost of an item has VAT in it, which its deliveries tell. What a cost means is written in shared/item-cost.mjs.
import { dec, has, isBlank, listAll, listNewest } from './commands/common.mjs';
import { paidForOne } from '../shared/item-cost.mjs';
import { rateOf } from '../shared/tax-rates.mjs';

const mayRead = (store, type) => has(store, type) && store.can('read', type);
const isBought = (line) => !line.ReturnOf;
const [LOOK, ASKED_ONE_BY_ONE, LATELY] = [20, 20, 2000];

const newestOf = async (store, item) => listNewest(store, 'receiptLine', { where: { Item: item }, limit: LOOK });

/** The line an item was last bought with, or undefined. */
export async function lastBought(store, item) {
  const newest = await newestOf(store, item);
  return newest.find(isBought) ?? (newest.capped ? (await listAll(store, 'receiptLine', { where: { Item: item } })).find(isBought) : undefined);
}

/** The line the cost of an item came from: the last one bought at that cost, or else the last one. `lines` has the newest first. */
export function lineOfCost(cost, lines) {
  const bought = lines.filter(isBought);
  return (isBlank(cost) ? undefined : bought.find((line) => dec(line.Qty).cmp(0) > 0 && paidForOne(line).round(2).eq(dec(cost).round(2)))) ?? bought[0];
}

/** The ids of the suppliers that charge no VAT, a Set. */
export const suppliersWithoutVat = async (store) => new Set((await listAll(store, 'supplier')).filter((supplier) => !supplier.ChargesVat).map((supplier) => supplier.id));

/**
 * Which of these items have a cost that a supplier without VAT charged, a Set of ids. An item that was never bought is taken as one with VAT in its
 * cost, and so is every item for somebody who may not see deliveries. Without `items` it answers for all of them.
 */
export async function costsWithoutVat(store, items) {
  if (!mayRead(store, 'receiptLine') || !mayRead(store, 'supplier') || !(await listAll(store, 'taxSetting')).some((setting) => setting.VatRegistered)) return new Set();
  const free = await suppliersWithoutVat(store);
  if (free.size === 0) return new Set();
  items ??= await listAll(store, 'item');
  const linesOf = items.length > ASKED_ONE_BY_ONE ? await latelyBought(store) : (item) => newestOf(store, item);
  const isFree = await Promise.all(items.map(async (item) => free.has(lineOfCost(item.Cost, await linesOf(item.id))?.Supplier)));
  return new Set(items.filter((_, i) => isFree[i]).map((item) => item.id));
}

/** The newest delivery lines of an item, from one reading for all items. Only what was not bought lately is asked for by itself. */
async function latelyBought(store) {
  const [newest, byItem] = [await listNewest(store, 'receiptLine', { limit: LATELY }), new Map()];
  for (const line of newest) byItem.set(line.Item, [...(byItem.get(line.Item) ?? []), line]);
  return (item) => byItem.get(item) ?? (newest.capped ? newestOf(store, item) : []);
}

/** What tells whether the goods of a delivery came at another cost than the one on their item: what `newCosts` takes. */
export async function costsToCompare(store, receipt) {
  const items = [...new Set(receipt.lines.map((line) => line.Item))];
  const [settings, terms, free, lines] = await Promise.all([
    listAll(store, 'taxSetting'), has(store, 'itemTerms') ? listAll(store, 'itemTerms') : [], suppliersWithoutVat(store), Promise.all(items.map((item) => newestOf(store, item))),
  ]);
  const [vat, own] = [new Map(terms.map((row) => [row.Item, row.Vat])), new Map(items.map((item, i) => [item, lines[i]]))];
  return { tax: rateOf(settings, receipt.BusinessDate), vatOf: (item) => vat.get(item), linesOf: (item) => own.get(item) ?? [], free };
}
