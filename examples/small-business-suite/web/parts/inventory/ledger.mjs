// The stock ledger. Every movement is on the entry that caused it: a movement, a line of a sale or a line of a delivery. Read together they are the
// stock card, and their sum must be what the stock level says.
import { ZERO, addDays, between, byId, cmp, dec, has, listAll, orZero, sumOf } from './commands/common.mjs';
import { leftMoving } from './commands/stock.mjs';

/** Movements that belong to a numbered entry: a transfer, a pack opened or made, a count or a voided sale. */
const NUMBERED = new Set(['TransferOut', 'TransferIn', 'ConvertOut', 'ConvertIn', 'Count', 'SaleVoid']);
const SOURCES = [
  { type: 'stockMove', at: (row) => row.At, kind: (row) => row.Kind, parent: (row) => (NUMBERED.has(row.Kind) ? row.SourceId : null) },
  { type: 'saleLine', at: (row) => row.createdAt, kind: (row) => (row.ReturnOf ? 'SaleReturn' : 'Sale'), parent: (row) => row.Sale },
  { type: 'receiptLine', at: (row) => row.createdAt, kind: (row) => (row.ReturnOf ? 'SupplierReturn' : 'Receipt'), parent: (row) => row.Receipt },
];

const asMove = ({ type, at, kind, parent }) => (row) => ({
  id: row.id, type, kind: kind(row), at: at(row), date: row.BusinessDate, item: row.Item, location: row.Location, level: row.Level, seq: row.StockSeq, parent: parent(row),
  qty: dec(row.StockQty), value: orZero(row.StockValue).add(orZero(row.CostFix)), costFix: orZero(row.CostFix), after: dec(row.StockAfter), valueAfter: dec(row.ValueAfter),
  note: row.Note ?? '', reason: row.Reason ?? '',
});

/** Movements of one level, or of every level dated within { from, to }. */
export async function movements(store, { level, from, to }) {
  const lists = await Promise.all(SOURCES.filter(({ type }) => has(store, type)).map(async (source) => {
    const rows = level ? await listAll(store, source.type, { where: { Level: level } }) : await between(store, source.type, { from, to });
    return { capped: rows.capped, rows: rows.filter((row) => row.Level).map(asMove(source)) };
  }));
  return Object.assign(lists.flatMap(({ rows }) => rows), { capped: lists.some(({ capped }) => capped) });
}

/** What a level holds. A movement that was started and never told why is not counted, because the next one undoes it. */
async function held(store, level) {
  const left = level.state === 'Moving' ? await leftMoving(store, level.id, level) : {};
  return { balance: orZero(level.Balance), value: orZero(level.Value), average: orZero(level.AverageCost), ...left };
}

/** On hand by item and place, now or at the end of an earlier day. Amounts are exact decimals. */
export async function onHand(store, { location, date } = {}) {
  const [levels, items, places] = await Promise.all([listAll(store, 'stockLevel', { where: location ? { Location: location } : {} }), listAll(store, 'item'), listAll(store, 'location')]);
  const holds = await Promise.all(levels.map((level) => held(store, level)));
  const later = date ? await movements(store, { from: addDays(date, 1), to: '9999-12-31' }) : [];
  const since = new Map();
  for (const move of later) since.set(move.level, [...(since.get(move.level) ?? []), move]);
  const item = byId(items);
  const place = byId(places);
  const rows = levels.map((level, index) => {
    const after = since.get(level.id) ?? [];
    const qty = holds[index].balance.sub(sumOf(after, 'qty'));
    const value = holds[index].value.sub(sumOf(after, 'value'));
    return { level, item: item.get(level.Item), location: place.get(level.Location), qty, value, average: qty.cmp(0) > 0 ? value.div(qty).round(4) : date ? ZERO : holds[index].average };
  });
  rows.sort((a, b) => cmp(a.item.Name, b.item.Name) || cmp(a.location.Name, b.location.Name));
  return Object.assign(rows, { capped: Boolean(levels.capped || items.capped || later.capped) });
}
