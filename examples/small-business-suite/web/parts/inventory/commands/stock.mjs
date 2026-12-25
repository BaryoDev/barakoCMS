// Moving stock. Every movement is three steps on one stock level: the level moves, the line that tells why is written and takes its
// value and the new balance from the level, and the level settles by naming that line. The server works out the average cost and
// the balance inside the save, so two tills that sell the last piece cannot both have it.
//
// Average cost: goods come in at what they cost. Goods go out at value on hand / quantity on hand, rounded to the
// centavo for the whole movement, and the last piece takes all the value that is left. Goods sold before they were
// received go out at the last average, and the delivery that covers them carries the difference as CostFix.
import {
  ZERO, byId, cost4, costFrom, create, dec, fail, first, isBlank, itemsFor, levelId, listNewest, orZero, qtyText, stored, transition,
} from './common.mjs';

async function stockSettings(store) {
  return (await first(store, 'stockSetting')) ?? {};
}

export async function placeFor(store, wanted, field = 'location') {
  const id = wanted ?? (await stockSettings(store)).Location;
  const entry = id ? await store.get(id) : null;
  if (entry?.type !== 'location') fail('Choose the store or warehouse.', field);
  return { ...entry.data, id: entry.id };
}

/** The stock levels a command will move, read once. `need` is [{ item: entry, location: id }]. */
export async function openLevels(store, need) {
  const { BelowZero } = await stockSettings(store);
  const ids = new Map(need.map(({ item, location }) => [levelId(item.id, location), { item, location }]));
  const found = byId((await Promise.all([...ids.keys()].map((id) => store.get(id)))).filter(Boolean));
  const levels = new Map(await Promise.all([...ids].map(async ([id, { item, location }]) => {
    const { data, state } = found.get(id) ?? {};
    const left = state === 'Moving' ? await leftMoving(store, id, data) : {};
    return [id, { id, item, location, made: Boolean(data), balance: orZero(data?.Balance), value: orZero(data?.Value), average: orZero(data ? data.AverageCost : item.Cost), ...left }];
  })));
  const finishLeft = () => [...levels.values()].filter((level) => level.heal).flatMap(makeLevel);
  return { of: (item, location) => levels.get(levelId(item.id, location)), finishLeft, refuses: BelowZero === 'Refuse', warnings: [] };
}

/** A movement somebody started at the server and never finished: it is settled when its line is there, and undone when nothing tells why. */
export async function leftMoving(store, id, { Seq, Before, ValueBefore, CostBefore, MoveSign }) {
  if (Number(MoveSign) === 0) return { heal: transition(id, 'Keep') };
  const types = ['stockMove', 'saleLine', 'receiptLine'].filter((type) => store.definition(type) && store.can('read', type));
  // A rule wrote the number of the movement on the line as text, which a server does not find by a number, so the lines are read and compared here.
  // While the level is moving no other movement is saved on it, so the line is among those saved last. One save has room for less than a hundred.
  const lines = (await Promise.all(types.map((type) => listNewest(store, type, { where: { Level: id }, limit: 100 })))).flat();
  const line = lines.find((row) => String(row.StockSeq) === String(Seq));
  return line ? { heal: settle(id, line.id) } : { heal: transition(id, 'Undo'), balance: orZero(Before), value: orZero(ValueBefore), average: orZero(CostBefore) };
}

const settle = (level, line) => transition(level, 'Settle', { Line: line });

const makeLevel = (level) => {
  const { heal } = level;
  delete level.heal;
  if (heal) return [heal];
  if (level.made) return [];
  level.made = true;
  return [create('stockLevel', level.id, { Item: level.item.id, Location: level.location, CostBefore: cost4(level.average) })];
};

const withStock = (line, level, qty) => ({ ...line, data: { ...line.data, Level: level.id, StockQty: qty.toNumber() } });

/** Stock leaves at average cost. `line` is the create step of the entry that says why. */
export function takeOut(levels, item, location, qty, line) {
  const level = levels.of(item, location);
  const left = level.balance.sub(qty);
  if (left.cmp(0) < 0) {
    const text = `${item.Name}: ${qtyText(level.balance)} on hand, ${qtyText(qty)} needed.`;
    if (levels.refuses) fail(text, 'qty');
    levels.warnings.push(text);
  }
  level.balance = left;
  return [...makeLevel(level), transition(level.id, 'Issue', { MoveQty: qty.toNumber() }), withStock(line, level, qty.neg()), settle(level.id, line.id)];
}

/**
 * Goods stay where they are but are promised to somebody. The level is changed on the way, so that this and a sale of the same goods wait for each other.
 * `line` is the create step of the entry that holds them, and `free` what is not promised to others yet.
 */
export function setAside(levels, item, location, qty, free, line) {
  const level = levels.of(item, location);
  if (free.cmp(qty) < 0) {
    const text = `${item.Name}: ${qtyText(free)} can be put aside, ${qtyText(qty)} needed.`;
    if (levels.refuses) fail(text, 'qty');
    levels.warnings.push(text);
  }
  return [...makeLevel(level), transition(level.id, 'SetAside', { MoveQty: qty.toNumber() }), { ...line, data: { ...line.data, Level: level.id } }, transition(level.id, 'Keep')];
}

/**
 * Stock comes in with a value: what it cost, or what it left with. Goods worth nothing spoil the average cost, so they come in only as free goods. A
 * delivery asks the person; a correction says it in a warning.
 */
export function bringIn(levels, item, location, qty, value, line) {
  const level = levels.of(item, location);
  level.balance = level.balance.add(qty);
  return [...makeLevel(level), transition(level.id, 'Receive', { MoveQty: qty.toNumber(), GivenValue: stored(value), ...(dec(stored(value)).isZero() && { FreeGoods: true }) }), withStock(line, level, qty), settle(level.id, line.id)];
}

/** From one place to another at the same value, which the server copies across. */
export function carry(levels, item, from, to, qty, outLine, inLine) {
  return across(levels, levels.of(item, from), levels.of(item, to), { out: qty, made: qty, transition: 'Arrive' }, outLine, inLine);
}

/** Packs into the pieces they hold, or pieces into packs, in one place and at the same value. */
export function convert(levels, { from, to, location, out, made, pack, transition }, outLine, inLine) {
  return across(levels, levels.of(from, location), levels.of(to, location), { out, made, transition, with: { Pack: pack } }, outLine, inLine);
}

/** What leaves one level comes into the other at the value it left with. The level it left settles only after that value was read. */
function across(levels, source, target, { out, made, transition: name, with: more }, outLine, inLine) {
  const left = takeOut(levels, source.item, source.location, out, outLine);
  target.balance = target.balance.add(made);
  return [
    ...makeLevel(target), ...left.slice(0, -1),
    transition(target.id, name, { MoveQty: made.toNumber(), FromLevel: source.id, ...more }), withStock(inLine, target, made),
    left.at(-1), settle(target.id, inLine.id),
  ];
}

export async function stockItems(store, lines) {
  if (!Array.isArray(lines) || lines.length === 0) fail('Add at least one item.', 'lines');
  const items = await itemsFor(store, lines.map((line) => line.item));
  for (const item of items.values()) if (!item.TrackStock) fail(`${item.Name} has no stock to move. Turn on "Track stock" for it first.`, 'lines');
  return items;
}

/** Two lines for one item must not both be compared with the same balance on hand. */
export function noRepeats(lines) {
  const seen = new Set();
  for (const { item } of lines) {
    if (seen.has(item)) fail('An item is on the list twice. Put it on one line.', 'lines');
    seen.add(item);
  }
}

export const unitCostOf = (line, item, level) => (isBlank(line.unitCost) ? (level?.average.isZero() ? dec(item.Cost ?? 0) : level?.average ?? ZERO) : costFrom(line.unitCost, 'unitCost'));

/** What a change in quantity adds to the value of a level, or takes from it, before it is made. The server works it out the same way when it is. */
export function valueOfChange(item, { balance, value, average }, change) {
  if (change.cmp(0) >= 0) return dec(stored(change.mul(unitCostOf({}, item, { average })))).round(2);
  const qty = change.neg();
  if (balance.cmp(0) <= 0) return change.mul(average).round(2);
  if (qty.cmp(balance) < 0) return value.mul(qty).div(balance).round(2).neg();
  return value.add(qty.sub(balance).mul(average).round(2)).neg();
}
