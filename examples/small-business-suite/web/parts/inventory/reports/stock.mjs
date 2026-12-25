// What is on hand, what it is worth, how it got there, and what to buy.
import { ZERO, byId, dec, getOne, has, isBlank, levelId, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { openLevels, valueOfChange } from '../commands/stock.mjs';
import { lastBought } from '../item-costs.mjs';
import { paidForOne } from '../../shared/item-cost.mjs';
import { openLayaways } from '../../shared/open-sales.mjs';
import { purchaseOrders } from './purchases.mjs';
import { CORRECTIONS, addMoves, madeBefore, mendKept, movements, onHand, sinceKept, stockBetween, withoutCounterpart } from '../ledger.mjs';

const plain = ({ item, location, qty, value, average }) => ({
  item: item.id, code: item.Code, name: item.Name, unit: item.Unit, category: item.Category ?? null, price: item.Price ?? null, location: location.id, place: location.Name,
  qty: qty.toNumber(), value: stored(value), average: average.toNumber(),
});

/** { location, date }. Below zero means sold before it was received. `reserved` is held for open layaways. */
export async function stockOnHand(store, { location, date } = {}) {
  const [rows, held] = await Promise.all([onHand(store, { location, date }), reserved(store)]);
  return {
    date: date ?? null,
    rows: rows.map((row) => ({ ...plain(row), reserved: orZero(held.get(row.level.id)).toNumber(), reorderLevel: row.item.ReorderLevel ?? null, isBelowZero: row.qty.cmp(0) < 0 })),
    totals: { items: rows.length, value: stored(sumOf(rows, 'value')) },
  };
}

/** Goods promised to an open layaway, by stock level. */
async function reserved(store) {
  const held = new Map();
  if (!has(store, 'sale')) return held;
  const [layaways, units, [settings]] = await Promise.all([openLayaways(store), listAll(store, 'itemUnit'), listAll(store, 'stockSetting')]);
  for (const layaway of layaways) {
    for (const line of layaway.Basket.lines) {
      const factor = units.find((unit) => unit.Item === line.item && [unit.id, unit.Name].includes(line.unit))?.Factor ?? 1;
      const key = levelId(line.item, layaway.Location ?? settings?.Location);
      held.set(key, orZero(held.get(key)).add(dec(line.qty).mul(factor)));
    }
  }
  return held;
}

/** The value of the stock at the end of a day, by category: { date, location }. */
export async function valuation(store, { location, date } = {}) {
  const [rows, categories] = await Promise.all([onHand(store, { location, date }), listAll(store, 'itemCategory')]);
  const named = byId(categories);
  const groups = new Map();
  for (const row of rows) {
    const key = row.item.Category ?? '';
    groups.set(key, [...(groups.get(key) ?? []), row]);
  }
  const byCategory = [...groups].map(([id, list]) => ({ category: named.get(id)?.Name ?? 'No category', items: list.length, value: stored(sumOf(list, 'value')) }));
  return { date: date ?? null, rows: rows.map(plain), byCategory: byCategory.sort((a, b) => b.value - a.value), total: stored(sumOf(rows, 'value')) };
}

/** Every movement of one item in one place: { item, location, from, to }, with what was there before `from`. */
export async function stockCard(store, { item: id, location, from = '0000-01-01', to = '9999-12-31' }) {
  const level = levelId(id, location);
  const [item, place, { moves: shown, start }] = await Promise.all([
    getOne(store, 'item', id, 'Choose an item.', 'item'), getOne(store, 'location', location, 'Choose the store or warehouse.', 'location'), stockBetween(store, { level, from, to }),
  ]);
  const opening = start(level);
  shown.sort((a, b) => a.seq - b.seq);
  const numbers = await numbersOf(store, shown);
  const rows = shown.map((move) => ({
    id: move.id, date: move.date, at: move.at, kind: move.kind, reason: move.reason, number: numbers.get(move.parent) ?? '', note: move.note,
    in: move.qty.cmp(0) > 0 ? move.qty.toNumber() : 0, out: move.qty.cmp(0) < 0 ? move.qty.neg().toNumber() : 0, value: stored(move.value), costFix: stored(move.costFix), balance: move.after.toNumber(), valueAfter: stored(move.valueAfter),
  }));
  return {
    item, location: place, opening: { qty: opening.qty.toNumber(), value: stored(opening.value) }, rows,
    closing: { qty: opening.qty.add(sumOf(shown, 'qty')).toNumber(), value: stored(opening.value.add(sumOf(shown, 'value'))) },
  };
}

async function numbersOf(store, moves) {
  const ids = [...new Set(moves.map((move) => move.parent).filter(Boolean))];
  const found = await Promise.all(ids.map((id) => store.get(id)));
  return new Map(found.filter(Boolean).map((entry) => [entry.id, entry.data.Number]));
}

/**
 * Items at or below their reorder level, all places together, with what is already on order and the last cost. The suggestion brings stock to twice the
 * reorder level.
 */
export async function reorder(store) {
  const [levels, items, orders, suppliers] = await Promise.all([onHand(store), listAll(store, 'item'), purchaseOrders(store), listAll(store, 'supplier')]);
  const coming = groupSum(orders.rows.flatMap((order) => order.lines), (line) => line.Item, (line) => dec(line.left).mul(line.Factor));
  const held = groupSum(levels, (row) => row.item.id, (row) => row.qty);
  const named = byId(suppliers);
  const low = items.filter((item) => item.TrackStock && !item.Inactive && !isBlank(item.ReorderLevel)).map((item) => {
    const onOrder = orZero(coming.get(item.id));
    const qty = orZero(held.get(item.id));
    const expected = qty.add(onOrder);
    return { item, qty, onOrder, expected, needed: dec(item.ReorderLevel).mul(2).sub(expected) };
  }).filter(({ item, expected }) => expected.cmp(item.ReorderLevel) <= 0);
  low.sort((a, b) => (a.item.Name < b.item.Name ? -1 : 1));
  const rows = await Promise.all(low.map(async (row) => ({ ...row, last: await lastBought(store, row.item.id) })));
  return {
    rows: rows.map(({ item, qty, onOrder, expected, last, needed }) => ({
      item: item.id, code: item.Code, name: item.Name, unit: item.Unit, qty: qty.toNumber(), onOrder: onOrder.toNumber(), expected: expected.toNumber(), reorderLevel: item.ReorderLevel, suggested: needed.toNumber(),
      supplier: last?.Supplier ?? null, supplierName: named.get(last?.Supplier)?.Name ?? '', lastCost: last ? paidForOne(last).round(4).toNumber() : item.Cost ?? null,
    })),
  };
}

function groupSum(rows, keyOf, amountOf) {
  const sums = new Map();
  for (const row of rows) sums.set(keyOf(row), orZero(sums.get(keyOf(row))).add(amountOf(row)));
  return sums;
}

/** A sheet to count with: { location, category }. What the program expects is left off, so the count is honest; ask for it with `withExpected`. */
export async function countSheet(store, { location, category, withExpected = false }) {
  const [rows, categories] = await Promise.all([onHand(store, { location }), listAll(store, 'itemCategory')]);
  const named = byId(categories);
  const shown = rows.filter((row) => !row.item.Inactive && (!category || row.item.Category === category));
  const sheet = shown.map(({ item, qty }) => ({
    item: item.id, code: item.Code, barcode: item.Barcode ?? '', name: item.Name, unit: item.Unit, category: named.get(item.Category)?.Name ?? '', ...(withExpected && { expected: qty.toNumber() }),
  }));
  return { rows: sheet };
}

/** One count with its differences and what they are worth: { count }. A difference that waits shows the value it would be posted with now. */
export async function countReport(store, { count: id }) {
  const count = await getOne(store, 'stockCount', id, 'Choose the count.', 'count');
  const [items, moves] = await Promise.all([listAll(store, 'item'), listAll(store, 'stockMove', { where: { SourceId: id, Kind: 'Count' } })]);
  const named = byId(items);
  const levels = await openLevels(store, count.Lines.map((line) => ({ item: named.get(line.Item) ?? { id: line.Item }, location: count.Location })));
  const posted = new Map(moves.map((move) => [move.Item, move]));
  const rows = count.Lines.map((line) => {
    const item = named.get(line.Item);
    const difference = dec(line.Counted).sub(line.Expected);
    const move = posted.get(line.Item);
    const value = move ? dec(move.StockValue) : valueOfChange(item ?? {}, levels.of({ id: line.Item }, count.Location), difference);
    return { item: line.Item, code: item?.Code ?? '', name: item?.Name ?? '', unit: item?.Unit ?? '', expected: line.Expected, counted: line.Counted, difference: difference.toNumber(), value: stored(value), posted: Boolean(move) };
  });
  return { count, rows, differences: rows.filter((row) => row.difference !== 0).length, total: stored(sumOf(rows, 'value')) };
}

/**
 * Compares every stock level with the sum of its movements. An empty list is what it should be. Where there are more movements than can be read, it starts
 * from the balances kept last, and `since` is that day.
 */
export async function checkStock(store, { isMended = false } = {}) {
  const levels = await listAll(store, 'stockLevel');
  const { until, held, moves } = await everyMovement(store);
  // What was sold after the levels were read is not in them.
  const counted = madeBefore(moves, new Map(levels.map((level) => [level.id, level.Seq])));
  const sums = addMoves(counted, held);
  const movedOf = (level) => sums.get(level.id) ?? { qty: ZERO, value: ZERO };
  const rows = levels.filter((level) => !orZero(level.Balance).eq(movedOf(level).qty) || !orZero(level.Value).eq(movedOf(level).value))
    .map((level) => ({ level: level.id, item: level.Item, location: level.Location, qty: level.Balance, moved: movedOf(level).qty.toNumber(), value: level.Value, movedValue: stored(movedOf(level).value) }));
  if (rows.length > 0 && until && !isMended && await mendKept(store)) return checkStock(store, { isMended: true });
  return { checked: levels.length, movements: counted.length, rows, since: until };
}

async function everyMovement(store) {
  try {
    return { until: null, held: new Map(), moves: await movements(store, {}) };
  } catch (error) {
    const kept = error.cutOff && !error.onDevice ? await sinceKept(store) : null;
    if (!kept) throw error;
    return kept;
  }
}

/** Adjustments, own use, count differences, and with `alone` every movement that names something that is not there: { from, to }. */
export async function adjustments(store, { from, to }) {
  const [moves, items] = await Promise.all([movements(store, { from, to }), listAll(store, 'item')]);
  const named = byId(items);
  const alone = await withoutCounterpart(store, moves);
  const rows = moves.filter((move) => CORRECTIONS.has(move.kind) || alone.has(move.id)).sort((a, b) => (a.date + a.at < b.date + b.at ? -1 : 1));
  const shown = rows.map((move) => ({
    id: move.id, date: move.date, kind: move.kind, alone: alone.has(move.id), reason: move.reason, note: move.note, name: named.get(move.item)?.Name ?? '', qty: move.qty.toNumber(), value: stored(move.value),
  }));
  return { rows: shown, total: stored(sumOf(rows, 'value')) };
}
