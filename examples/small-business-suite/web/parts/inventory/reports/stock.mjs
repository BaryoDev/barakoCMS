// What is on hand, what it is worth, how it got there, and what to buy.
import { ZERO, byId, dec, flat, getOne, has, isBlank, levelId, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { CORRECTIONS, movements, onHand, withoutCounterpart } from '../ledger.mjs';

const plain = ({ item, location, qty, value, average }) => ({
  item: item.id, code: item.Code, name: item.Name, unit: item.Unit, category: item.Category ?? null, price: item.Price ?? null, location: location.id, place: location.Name,
  qty: qty.toNumber(), value: stored(value), average: average.toNumber(),
});

/** { location, date }. Below zero means sold before it was received. `reserved` is held for open layaways. */
export async function stockOnHand(store, { location, date } = {}) {
  const [rows, held] = await Promise.all([onHand(store, { location, date }), reserved(store)]);
  return {
    date: date ?? null, capped: rows.capped,
    rows: rows.map((row) => ({ ...plain(row), reserved: orZero(held.get(row.level.id)).toNumber(), reorderLevel: row.item.ReorderLevel ?? null, isBelowZero: row.qty.cmp(0) < 0 })),
    totals: { items: rows.length, value: stored(sumOf(rows, 'value')) },
  };
}

/** Goods promised to an open layaway, by stock level. */
async function reserved(store) {
  const held = new Map();
  if (!has(store, 'sale')) return held;
  const [layaways, units, [settings]] = await Promise.all([listAll(store, 'sale', { where: { Kind: 'Layaway' }, state: 'Open' }), listAll(store, 'itemUnit'), listAll(store, 'stockSetting')]);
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
  return { date: date ?? null, rows: rows.map(plain), byCategory: byCategory.sort((a, b) => b.value - a.value), total: stored(sumOf(rows, 'value')), capped: rows.capped };
}

/** Every movement of one item in one place: { item, location, from, to }, with what was there before `from`. */
export async function stockCard(store, { item: id, location, from = '0000-01-01', to = '9999-12-31' }) {
  const [item, place, moves] = await Promise.all([
    getOne(store, 'item', id, 'Choose an item.', 'item'), getOne(store, 'location', location, 'Choose the store or warehouse.', 'location'), movements(store, { level: levelId(id, location) }),
  ]);
  moves.sort((a, b) => a.seq - b.seq);
  const before = moves.filter((move) => move.date < from);
  const shown = moves.filter((move) => move.date >= from && move.date <= to);
  const numbers = await numbersOf(store, shown);
  const opening = { qty: sumOf(before, 'qty'), value: sumOf(before, 'value') };
  const rows = shown.map((move) => ({
    id: move.id, date: move.date, at: move.at, kind: move.kind, reason: move.reason, number: numbers.get(move.parent) ?? '', note: move.note,
    in: move.qty.cmp(0) > 0 ? move.qty.toNumber() : 0, out: move.qty.cmp(0) < 0 ? move.qty.neg().toNumber() : 0, value: stored(move.value), costFix: stored(move.costFix), balance: move.after.toNumber(), valueAfter: stored(move.valueAfter),
  }));
  return {
    item, location: place, opening: { qty: opening.qty.toNumber(), value: stored(opening.value) }, rows,
    closing: { qty: opening.qty.add(sumOf(shown, 'qty')).toNumber(), value: stored(opening.value.add(sumOf(shown, 'value'))) }, capped: moves.capped,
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
  const [levels, items, orders, lines, receipts, suppliers] = await Promise.all([
    onHand(store), listAll(store, 'item'), listAll(store, 'purchaseOrder', { state: 'Approved' }), listAll(store, 'purchaseLine'), listAll(store, 'receiptLine'), listAll(store, 'supplier'),
  ]);
  const open = byId(orders);
  const received = groupSum(receipts, (row) => row.OrderLine, (row) => row.Qty);
  const coming = groupSum(lines.filter((line) => open.has(line.Order)), (line) => line.Item, (line) => {
    const left = dec(line.Qty).sub(orZero(received.get(line.id)));
    return left.cmp(0) > 0 ? left.mul(line.Factor) : ZERO;
  });
  const held = groupSum(levels, (row) => row.item.id, (row) => row.qty);
  const bought = new Map();
  for (const row of receipts) if (!row.ReturnOf && !bought.has(row.Item)) bought.set(row.Item, row);
  const named = byId(suppliers);
  const rows = items.filter((item) => item.TrackStock && !item.Inactive && !isBlank(item.ReorderLevel)).map((item) => {
    const onOrder = orZero(coming.get(item.id));
    const qty = orZero(held.get(item.id));
    const last = bought.get(item.id);
    const expected = qty.add(onOrder);
    return { item, qty, onOrder, expected, last, needed: dec(item.ReorderLevel).mul(2).sub(expected) };
  }).filter(({ item, expected }) => expected.cmp(item.ReorderLevel) <= 0);
  rows.sort((a, b) => (a.item.Name < b.item.Name ? -1 : 1));
  return {
    rows: rows.map(({ item, qty, onOrder, expected, last, needed }) => ({
      item: item.id, code: item.Code, name: item.Name, unit: item.Unit, qty: qty.toNumber(), onOrder: onOrder.toNumber(), expected: expected.toNumber(), reorderLevel: item.ReorderLevel, suggested: needed.toNumber(),
      supplier: last?.Supplier ?? null, supplierName: named.get(last?.Supplier)?.Name ?? '', lastCost: last ? dec(last.NetCost).add(last.InputVat).div(dec(last.Qty).mul(last.Factor)).round(4).toNumber() : item.Cost ?? null,
    })),
    capped: [levels, items, orders, lines, receipts].some((list) => list.capped),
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
  return { rows: sheet, capped: rows.capped };
}

/** One count with its differences and what they are worth: { count }. Posted differences show the value they were posted with. */
export async function countReport(store, { count: id }) {
  const count = await getOne(store, 'stockCount', id, 'Choose the count.', 'count');
  const [items, moves] = await Promise.all([listAll(store, 'item'), listAll(store, 'stockMove', { where: { SourceId: id, Kind: 'Count' } })]);
  const levels = byId((await Promise.all(count.Lines.map((line) => store.get(levelId(line.Item, count.Location))))).filter(Boolean).map(flat));
  const named = byId(items);
  const posted = new Map(moves.map((move) => [move.Item, move]));
  const rows = count.Lines.map((line) => {
    const item = named.get(line.Item);
    const difference = dec(line.Counted).sub(line.Expected);
    const move = posted.get(line.Item);
    const value = move ? dec(move.StockValue) : difference.mul(orZero(levels.get(levelId(line.Item, count.Location))?.AverageCost)).round(2);
    return { item: line.Item, code: item?.Code ?? '', name: item?.Name ?? '', unit: item?.Unit ?? '', expected: line.Expected, counted: line.Counted, difference: difference.toNumber(), value: stored(value), posted: Boolean(move) };
  });
  return { count, rows, differences: rows.filter((row) => row.difference !== 0).length, total: stored(sumOf(rows, 'value')) };
}

/** Compares every stock level with the sum of its movements. An empty list is what it should be. */
export async function checkStock(store) {
  const levels = await listAll(store, 'stockLevel');
  const moves = await movements(store, { from: '0000-01-01', to: '9999-12-31' });
  const qty = groupSum(moves, (move) => move.level, (move) => move.qty);
  const value = groupSum(moves, (move) => move.level, (move) => move.value);
  const rows = levels.filter((level) => !orZero(level.Balance).eq(orZero(qty.get(level.id))) || !orZero(level.Value).eq(orZero(value.get(level.id))))
    .map((level) => ({ level: level.id, item: level.Item, location: level.Location, qty: level.Balance, moved: orZero(qty.get(level.id)).toNumber(), value: level.Value, movedValue: stored(orZero(value.get(level.id))) }));
  return { checked: levels.length, movements: moves.length, rows, capped: Boolean(levels.capped || moves.capped) };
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
  return { rows: shown, total: stored(sumOf(rows, 'value')), capped: moves.capped };
}
