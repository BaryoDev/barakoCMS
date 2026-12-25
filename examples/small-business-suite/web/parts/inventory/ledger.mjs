// The stock ledger. Every movement is on the entry that caused it: a movement, a line of a sale or a line of a delivery. Read together they are the
// stock card, and their sum must be what the stock level says.
import { ZERO, addDays, byId, cmp, dayOf, dec, flat, has, isBlank, listAll, orZero, stored, sumOf } from './commands/common.mjs';
import { countOf } from '../../engine/whole.mjs';
import { newId } from '../../shell/new-id.mjs';
import { ONCE, fromNearest, keepInstead, keepSum, keptNear, mayKeep, undisturbed } from '../shared/kept.mjs';
import { leftMoving } from './commands/stock.mjs';

/** Movements that belong to a numbered entry: a transfer, a pack opened or made, a count, a correction or a voided sale. */
const NUMBERED = new Set(['TransferOut', 'TransferIn', 'ConvertOut', 'ConvertIn', 'Count', 'Adjust', 'SaleVoid']);
const SOURCES = [
  { type: 'stockMove', at: (row) => row.At, kind: (row) => row.Kind, parent: (row) => (NUMBERED.has(row.Kind) ? row.SourceId : null) },
  { type: 'saleLine', at: (row) => row.createdAt, kind: (row) => (row.ReturnOf ? 'SaleReturn' : 'Sale'), parent: (row) => row.Sale },
  { type: 'receiptLine', at: (row) => row.createdAt, kind: (row) => (row.ReturnOf ? 'SupplierReturn' : 'Receipt'), parent: (row) => row.Receipt },
];

const asMove = ({ type, at, kind, parent }) => (row) => ({
  id: row.id, type, kind: kind(row), at: at(row), date: row.BusinessDate, item: row.Item, location: row.Location, level: row.Level, seq: row.StockSeq, parent: parent(row),
  qty: dec(row.StockQty), value: orZero(row.StockValue).add(orZero(row.CostFix)), costFix: orZero(row.CostFix), after: dec(row.StockAfter), valueAfter: dec(row.ValueAfter),
  note: row.Note ?? '', reason: row.Reason ?? '', source: row.SourceId ?? null, by: row.EnteredBy ?? null,
});

const sourcesOf = (store) => SOURCES.filter(({ type }) => has(store, type));

/** Every movement dated within { from, to }, of one level when it is named. `most` as in whole(). */
export async function movements(store, { level, from, to, most }) {
  const days = from || to ? { BusinessDate: { ...(from && { gte: from }), ...(to && { lte: to }) } } : {};
  const lists = await Promise.all(sourcesOf(store).map(async (source) => {
    const rows = await listAll(store, source.type, { where: { ...days, ...(level && { Level: level }) } }, { most });
    return rows.filter((row) => row.Level).map(asMove(source));
  }));
  return lists.flat();
}

const KEPT = 'stock';
const LAST_DAY = '9999-12-31';
const NOTHING = { qty: ZERO, value: ZERO };
/** Lines of goods are only ever added, so their number says whether one came in later with an earlier day. */
const countsUntil = (store) => async (until) => Object.fromEntries(await Promise.all(sourcesOf(store).map(async ({ type }) => [type, await countOf(store, type, { BusinessDate: { lte: until } })])));
const daysApart = (a, b) => Math.abs(Date.parse(a) - Date.parse(b));

/** The movements that a level had made already when it was read. Those saved since are not in its balance. The levels and the movements carry the same number. */
export function madeBefore(moves, seqOf) {
  return moves.filter(({ level, seq }) => !seqOf.has(level) || isBlank(seqOf.get(level)) || isBlank(seq) || Number(seq) <= Number(seqOf.get(level)));
}

/** What the movements add up to: Map of a level to { qty, value }, on top of `sums`. */
export function addMoves(moves, sums = new Map()) {
  for (const { level, qty, value } of moves) {
    const sum = sums.get(level) ?? NOTHING;
    sums.set(level, { qty: sum.qty.add(qty), value: sum.value.add(value) });
  }
  return sums;
}

const sumsOf = (rows) => new Map(rows.map((row) => [row.Level, { qty: orZero(row.Qty), value: orZero(row.Value) }]));

/**
 * What each level held at the end of an earlier day: a function of its id. It starts from what is there now or from the balances kept nearest to that day,
 * whichever is closer, and takes the movements between. `now` is a map of { qty, value, seq }, and `level` is given when only one is asked for.
 */
const heldAt = (store, date, now, level) => fromNearest(store, KEPT, date, countsUntil(store), async (kept) => {
  if (!kept || daysApart(kept.until, date) >= daysApart(dayOf(new Date()), date)) return less(now, madeBefore(await movements(store, { level, from: addDays(date, 1) }), seqsOf(now)));
  const start = sumsOf(kept.rows);
  if (kept.until === date) return less(start, []);
  if (kept.until > date) return less(start, await movements(store, { level, from: addDays(date, 1), to: kept.until }));
  const sums = addMoves(await movements(store, { level, from: addDays(kept.until, 1), to: date }), start);
  return (id) => sums.get(id) ?? NOTHING;
});

const seqsOf = (now) => new Map([...now].map(([id, { seq }]) => [id, seq]));

function less(start, moves) {
  const moved = addMoves(moves);
  return (id) => {
    const [from, change] = [start.get(id) ?? NOTHING, moved.get(id) ?? NOTHING];
    return { qty: from.qty.sub(change.qty), value: from.value.sub(change.value) };
  };
}

const mayKeepStock = (store) => mayKeep(store) && has(store, 'stockLevel') && ['stockLevel', 'item', 'location', ...sourcesOf(store).map(({ type }) => type)].every((type) => store.can('read', type));
const asRow = ([Level, { qty, value }]) => ({ Level, Qty: qty.toNumber(), Value: stored(value) });
const holdsAny = ([, { qty, value }]) => !qty.isZero() || !value.isZero();

/** Keeps what every level held at the end of a day, unless that is done. True when it was kept now. */
export async function keepStock(store, ctx, until) {
  if (!mayKeepStock(store)) return false;
  const countsNow = countsUntil(store);
  // It is worked out from what is there now, so what is sold today counts as well.
  const read = async () => (await onHand(store, { date: until })).map((row) => [row.level.id, row]).filter(holdsAny).map(asRow);
  return keepSum(store, ctx, { of: KEPT, until, countsNow, watch: () => countsNow(LAST_DAY), read });
}

/** What was kept last and what moved since, for a check of the levels: { until, held, moves }, or null. */
export async function sinceKept(store) {
  const kept = await keptNear(store, KEPT, dayOf(new Date()), countsUntil(store));
  return kept && { until: kept.until, held: sumsOf(kept.rows), moves: await movements(store, { from: addDays(kept.until, 1) }) };
}

const isSame = (sums, others) => sums.size === others.size && [...sums].every(([id, { qty, value }]) => others.has(id) && qty.eq(others.get(id).qty) && value.eq(others.get(id).value));

/**
 * Counts every movement up to the day of the balance that is kept nearest to `date`, after that balance did not lead to what is there now. True when the
 * balance was wrong and is not used any more. False when it is right, so that something else is, and when there are more movements than can be read.
 */
export async function mendKept(store, date = dayOf(new Date())) {
  const countsNow = countsUntil(store);
  const kept = await keptNear(store, KEPT, date, countsNow);
  if (!kept) return false;
  const { until, counts } = kept;
  try {
    const moves = await undisturbed(() => countsNow(until), () => movements(store, { to: until, most: ONCE }));
    const sums = moves && new Map([...addMoves(moves)].filter(holdsAny));
    if (!sums || isSame(sums, sumsOf(kept.rows))) return false;
    await keepInstead(store, { id: newId }, kept, { of: KEPT, until, counts, rows: [...sums].map(asRow) });
    return true;
  } catch (error) {
    if (error.cutOff) return false;
    throw error;
  }
}

/** What was there before `from`, in one level or in all, and what moved from then until `to`: { levels, start, moves }. `start` is a function of the id of a level. */
export async function stockBetween(store, { level: id, from, to }, isMended = false) {
  const levels = id ? [await store.get(id)].filter(Boolean).map(flat) : await listAll(store, 'stockLevel');
  const holds = await Promise.all(levels.map((level) => held(store, level)));
  const now = new Map(levels.map((level, index) => [level.id, { qty: holds[index].balance, value: holds[index].value, seq: level.Seq }]));
  const start = from > '1900' ? await heldAt(store, addDays(from, -1), now, id) : () => NOTHING;
  const moves = (await movements(store, { level: id, from, to })).filter((move) => now.has(move.level));
  if (from <= '1900' || to < dayOf(new Date()) || isMended) return { levels, start, moves };
  // Everything until now was read, so it must come to what is there now.
  const moved = addMoves(madeBefore(moves, seqsOf(now)));
  const fits = ([level, { qty, value }]) => { const [first, change] = [start(level), moved.get(level) ?? NOTHING]; return qty.eq(first.qty.add(change.qty)) && value.eq(first.value.add(change.value)); };
  if ([...now].every(fits)) return { levels, start, moves };
  await mendKept(store, addDays(from, -1));
  return stockBetween(store, { level: id, from, to }, true);
}

/** Kinds that change the stock without a sale, a delivery or another place. */
export const CORRECTIONS = new Set(['Adjust', 'Count', 'Issue', 'IssueBack']);
const PAIRS = { TransferOut: 'TransferIn', TransferIn: 'TransferOut', ConvertOut: 'ConvertIn', ConvertIn: 'ConvertOut' };
const LEAVES = new Set(['TransferOut', 'ConvertOut', 'Issue']);
const COMES = new Set(['Opening', 'TransferIn', 'ConvertIn', 'IssueBack', 'SaleVoid']);

/**
 * The ids of movements that say they belong to something that is not there: a transfer that arrived nowhere or twice, a voided sale nobody voided. The
 * rules refuse these now, but an older edition let them in, and nobody would look for goods that left as an opening stock.
 */
export async function withoutCounterpart(store, moves) {
  const told = moves.filter((move) => move.type === 'stockMove');
  const read = new Map();
  const once = (id, ask) => read.get(id) ?? read.set(id, ask()).get(id);
  const entry = (id) => once(id, () => store.get(id));
  const siblings = (id) => once(`of ${id}`, async () => (await listAll(store, 'stockMove', { where: { SourceId: id } })).map(asMove(SOURCES[0])).reverse());
  const checks = await Promise.all(told.map(async (move) => ((await isExplained(store, move, { entry, siblings })) ? null : move.id)));
  return new Set(checks.filter(Boolean));
}

async function isExplained(store, move, { entry, siblings }) {
  const { kind, qty, source } = move;
  if ((LEAVES.has(kind) && qty.cmp(0) > 0) || (COMES.has(kind) && qty.cmp(0) < 0)) return false;
  if (kind === 'Opening') return Number(move.seq) <= 1;
  if (kind === 'Issue') return !source || (has(store, 'project') && (!store.can('read', 'project') || (await entry(source))?.type.toLowerCase() === 'project'));
  if (PAIRS[kind]) return Boolean(source) && pairOf(move, await siblings(source));
  if (kind === 'IssueBack') return Boolean(source) && withinTaken(move, await siblings(source), (await entry(source))?.data);
  if (kind === 'SaleVoid') return Boolean(source) && broughtBack(store, move, await siblings(source), entry);
  return true;
}

/** Matches what left with what arrived, one for one, in the order they were written. */
function pairOf(move, all) {
  const isTransfer = move.kind.startsWith('Transfer');
  const same = (kind) => all.filter((other) => other.kind === kind && (!isTransfer || (other.item === move.item && other.qty.abs().eq(move.qty.abs()))));
  return same(move.kind).findIndex((other) => other.id === move.id) < same(PAIRS[move.kind]).length;
}

const upTo = (move, all) => sumOf(all.slice(0, all.findIndex((other) => other.id === move.id) + 1), 'qty');
const withinTaken = (move, all, taken) => taken?.Kind === 'Issue' && upTo(move, all.filter((other) => other.kind === 'IssueBack')).add(taken.StockQty).cmp(0) <= 0;

async function broughtBack(store, move, all, entry) {
  if (!has(store, 'sale')) return false;
  if (!store.can('read', 'sale') || !store.can('read', 'saleLine')) return true;
  if ((await entry(move.source))?.state !== 'Voided') return false;
  const sold = sumOf(await listAll(store, 'saleLine', { where: { Sale: move.source, Level: move.level } }), 'StockQty');
  return upTo(move, all.filter((other) => other.kind === 'SaleVoid' && other.level === move.level)).add(sold).cmp(0) <= 0;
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
  const now = new Map(levels.map((level, index) => [level.id, { qty: holds[index].balance, value: holds[index].value, seq: level.Seq }]));
  const at = date ? await heldAt(store, date, now) : (id) => now.get(id);
  const item = byId(items);
  const place = byId(places);
  const rows = levels.map((level, index) => {
    const { qty, value } = at(level.id);
    return { level, item: item.get(level.Item), location: place.get(level.Location), qty, value, average: qty.cmp(0) > 0 ? value.div(qty).round(4) : date ? ZERO : holds[index].average };
  });
  rows.sort((a, b) => cmp(a.item.Name, b.item.Name) || cmp(a.location.Name, b.location.Name));
  return rows;
}
