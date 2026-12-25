// Packs that can be opened, what was opened, and how the price of an item came to be.
import { ZERO, between, byId, cmp, dec, listAll, listNewest, orZero, stored, sumOf } from '../commands/common.mjs';
import { onHand } from '../ledger.mjs';

/** Every pack with what is on hand of it and of the item inside: { location }. */
export async function packs(store, { location } = {}) {
  const [rows, items, levels] = await Promise.all([listAll(store, 'itemPack'), listAll(store, 'item'), onHand(store, { location })]);
  const named = byId(items);
  const have = (id) => levels.filter((row) => row.item.id === id).reduce((sum, row) => sum.add(row.qty), ZERO).toNumber();
  const shown = rows.filter((row) => !row.Inactive).map((row) => {
    const [pack, inside] = [named.get(row.Item), named.get(row.Holds)];
    return { id: row.id, item: pack.id, name: pack.Name, unit: pack.Unit, qty: have(pack.id), holds: inside.id, insideName: inside.Name, insideUnit: inside.Unit, insideQty: have(inside.id), factor: row.Factor };
  });
  return { rows: shown.sort((a, b) => cmp(a.name, b.name)) };
}

const NEWEST = 100;

/** Packs opened and made, newest first: { from, to, item }, where `item` is the pack or the item inside. Without days only the newest are read. */
export async function packHistory(store, { from, to, item } = {}) {
  const [known, items, staff, places] = await Promise.all([
    listAll(store, 'itemPack'), listAll(store, 'item'), listAll(store, 'staff'), listAll(store, 'location'),
  ]);
  const [pack, named, person, place] = [known, items, staff, places].map(byId);
  const kinds = item ? known.filter((one) => [one.Item, one.Holds].includes(item)).map((one) => ({ Pack: one.id })) : [{}];
  const lists = await Promise.all(kinds.map((where) => (from ? between(store, 'stockConversion', { from, to }, where) : listNewest(store, 'stockConversion', { where, limit: NEWEST }))));
  const wanted = lists.flat();
  const moves = await Promise.all(wanted.map((head) => listAll(store, 'stockMove', { where: { SourceId: head.id, Kind: 'ConvertIn' } })));
  const rows = wanted.map((head, index) => {
    const { Item, Holds } = pack.get(head.Pack);
    return {
      id: head.id, number: head.Number, date: head.BusinessDate, at: head.At, way: head.Way, name: named.get(Item).Name, packs: head.Packs, insideName: named.get(Holds).Name, insideUnit: named.get(Holds).Unit,
      pieces: head.Pieces, value: stored(sumOf(moves[index], 'StockValue')), place: place.get(head.Location)?.Name ?? '', staff: person.get(head.Staff)?.Name ?? '', note: head.Note ?? '',
    };
  });
  return { rows: rows.sort((a, b) => cmp(b.at, a.at)), capped: lists.some((list) => list.capped) };
}

/** Every price set for an item and its other units, newest first: { item }. `markup` is the true one, also when the price was typed. */
export async function priceHistory(store, { item }) {
  const [rows, units, staff] = await Promise.all([listAll(store, 'itemPrice', { where: { Item: item } }), listAll(store, 'itemUnit', { where: { Item: item } }), listAll(store, 'staff')]);
  const [unit, person] = [units, staff].map(byId);
  const shown = rows.map((row) => ({
    id: row.id, date: row.BusinessDate, at: row.At, unit: unit.get(row.Unit)?.Name ?? '', cost: row.Cost, costBefore: row.CostBefore ?? null, price: row.Price, priceBefore: row.PriceBefore ?? null,
    markup: orZero(row.Cost).isZero() ? null : dec(row.Markup).toNumber(), markupAsked: row.MarkupAsked ?? null, staff: person.get(row.Staff)?.Name ?? '', reason: row.Reason ?? '',
  }));
  return { rows: shown.sort((a, b) => cmp(b.at, a.at)) };
}

/** Prices suggested and not answered yet, the oldest first. */
export async function openSuggestions(store, { item } = {}) {
  if (!store.definition('priceSuggestion') || !store.can('read', 'priceSuggestion')) return { rows: [] };
  const [rows, items, units, staff] = await Promise.all([listAll(store, 'priceSuggestion', { where: item ? { Item: item } : {}, state: 'Open' }), listAll(store, 'item'), listAll(store, 'itemUnit'), listAll(store, 'staff')]);
  const [thing, unit, person] = [items, units, staff].map(byId);
  const shown = rows.map((row) => ({
    id: row.id, item: row.Item, name: thing.get(row.Item)?.Name ?? '', unit: unit.get(row.Unit)?.Name ?? thing.get(row.Item)?.Unit ?? '', date: row.BusinessDate, at: row.At, cost: row.Cost, price: row.Price,
    markup: orZero(row.Cost).isZero() ? null : dec(row.Markup).toNumber(), priceNow: (unit.get(row.Unit) ?? thing.get(row.Item))?.Price ?? null, staff: person.get(row.Staff)?.Name ?? '', reason: row.Reason ?? '',
  }));
  return { rows: shown.sort((a, b) => cmp(a.at, b.at)) };
}
