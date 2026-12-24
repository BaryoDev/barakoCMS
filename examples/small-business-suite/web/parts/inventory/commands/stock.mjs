// Moving stock. Every movement is three steps on one stock level: the level moves, the line that tells why is written and takes its
// value and the new balance from the level, and the level settles. The server works out the average cost and the balance
// inside the save, so two tills that sell the last piece cannot both have it.
//
// Average cost: goods come in at what they cost. Goods go out at value on hand / quantity on hand, rounded to the
// centavo for the whole movement, and the last piece takes all the value that is left. Goods sold before they were
// received go out at the last average, and the delivery that covers them carries the difference as CostFix.
import {
  ZERO, byId, cost4, create, dec, fail, first, isBlank, itemsFor, levelId, orZero, qtyText, stored, transition,
} from './common.mjs';

export async function stockSettings(store) {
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
  const levels = new Map([...ids].map(([id, { item, location }]) => {
    const data = found.get(id)?.data;
    return [id, { id, item, location, made: Boolean(data), balance: orZero(data?.Balance), average: orZero(data ? data.AverageCost : item.Cost) }];
  }));
  return { of: (item, location) => levels.get(levelId(item.id, location)), refuses: BelowZero === 'Refuse', warnings: [] };
}

const makeLevel = (level) => {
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
  return [...makeLevel(level), transition(level.id, 'Issue', { MoveQty: qty.toNumber() }), withStock(line, level, qty.neg()), transition(level.id, 'Settle')];
}

/** Stock comes in with a value: what it cost, or what it left with. */
export function bringIn(levels, item, location, qty, value, line) {
  const level = levels.of(item, location);
  level.balance = level.balance.add(qty);
  return [...makeLevel(level), transition(level.id, 'Receive', { MoveQty: qty.toNumber(), GivenValue: stored(value) }), withStock(line, level, qty), transition(level.id, 'Settle')];
}

/** From one place to another at the same value, which the server copies across. */
export function carry(levels, item, from, to, qty, outLine, inLine) {
  const source = levels.of(item, from);
  const target = levels.of(item, to);
  const out = takeOut(levels, item, from, qty, outLine);
  target.balance = target.balance.add(qty);
  return [
    ...makeLevel(target), ...out.slice(0, -1),
    transition(target.id, 'Arrive', { MoveQty: qty.toNumber(), FromLevel: source.id }), withStock(inLine, target, qty),
    out.at(-1), transition(target.id, 'Settle'),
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

export const unitCostOf = (line, item, level) => (isBlank(line.unitCost) ? (level?.average.isZero() ? dec(item.Cost ?? 0) : level?.average ?? ZERO) : dec(line.unitCost));
