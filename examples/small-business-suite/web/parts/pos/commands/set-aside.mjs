// Goods on an open layaway are still on the shelf, but nobody else may have them. Each kind of goods is kept by a `reservation`, which the server adds up
// when goods are put aside and when somebody else buys the same. A layaway from before there were reservations is known only by its ticket.
import { ZERO, create, fail, listAll, listNewest, orZero, qtyText, transition } from '../../inventory/commands/common.mjs';
import { openLevels, placeFor, setAside } from '../../inventory/commands/stock.mjs';
import { openLayaways } from '../../shared/open-sales.mjs';

const piecesOf = (lines) => {
  const pieces = new Map();
  for (const { data, item } of lines) if (item.TrackStock) pieces.set(item, (pieces.get(item) ?? ZERO).add(orZero(data.Qty).mul(data.Factor)));
  return pieces;
};

/** What open layaways hold of each item in this place, by item id. */
async function heldBy(store, { place, settings, except }) {
  const held = new Map();
  for (const layaway of await openLayaways(store)) {
    if (layaway.id === except || (layaway.Location ?? settings.Location) !== place.id) continue;
    for (const { item, qty, pieces } of layaway.Basket?.lines ?? []) held.set(item, (held.get(item) ?? ZERO).add(orZero(pieces ?? qty)));
  }
  return held;
}

/** The steps that keep the goods of a new layaway: { lines, location, sale }. */
export async function putAside(store, at, settings, { lines, location, sale }) {
  const wanted = piecesOf(lines);
  if (wanted.size === 0) return { steps: [], warnings: [] };
  const place = await placeFor(store, location);
  const [levels, held] = await Promise.all([openLevels(store, [...wanted.keys()].map((item) => ({ item, location: place.id }))), heldBy(store, { place, settings })]);
  const gone = await letGoOfEnded(store, [...wanted.keys()], place);
  const steps = [...wanted].flatMap(([item, qty]) => {
    const free = levels.of(item, place.id).balance.sub(held.get(item.id) ?? ZERO).max(0);
    return setAside(levels, item, place.id, qty, free, create('reservation', at.id(), { Sale: sale, Item: item.id, Location: place.id, Qty: qty.toNumber() }));
  });
  return { steps: [...gone, ...steps], warnings: levels.warnings };
}

/** Lets go of what a layaway held, once it is handed over or cancelled. */
export async function letGo(store, sale) {
  return (await listAll(store, 'reservation', { where: { Sale: sale }, state: 'Held' })).map((row) => transition(row.id, 'Release'));
}

/** A layaway that was ended without letting go of its goods would keep them from everybody. The next one who needs these goods lets them go. */
export async function letGoOfEnded(store, items, place) {
  const wanted = new Set(items.map((item) => item.id));
  if (wanted.size === 0) return [];
  const held = await heldOf(store, wanted, place);
  const ended = await Promise.all(held.map(async (row) => (await store.get(row.Sale))?.state !== 'Open'));
  return held.filter((row, index) => ended[index]).map((row) => transition(row.id, 'Release'));
}

/** What is put aside of these items. All that was ever put aside is read for an item, but not of every item. */
async function heldOf(store, wanted, place) {
  const newest = await listNewest(store, 'reservation', { where: { Location: place.id }, limit: 100 });
  const rows = newest.capped ? (await Promise.all([...wanted].map((Item) => listAll(store, 'reservation', { where: { Location: place.id, Item } })))).flat() : newest;
  return rows.filter((row) => row.state === 'Held' && wanted.has(row.Item));
}

/** Refuses or warns, as the shop does for stock below zero, when a sale would take goods somebody else is paying off. */
export async function heedLayaways(store, { stocked, place, settings, levels, except }) {
  if (stocked.length === 0) return;
  const held = await heldBy(store, { place, settings, except });
  for (const [item, qty] of piecesOf(stocked)) {
    const aside = held.get(item.id);
    if (!aside) continue;
    const { balance } = levels.of(item, place.id);
    if (balance.sub(qty).cmp(0) < 0 || balance.sub(qty).cmp(aside) >= 0) continue;
    const text = `${item.Name}: ${qtyText(balance)} on hand, but ${qtyText(aside)} put aside for a layaway.`;
    if (levels.refuses) fail(text, 'qty');
    levels.warnings.push(text);
  }
}
