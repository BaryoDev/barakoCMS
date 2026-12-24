// Goods on an open layaway are still on the shelf, so the till counts them as gone. Only the till can: a rule of the server cannot add up what is inside a ticket.
import { ZERO, fail, listAll, orZero, qtyText } from '../../inventory/commands/common.mjs';

/** What open layaways hold of each item in this place, by item id. */
async function setAside(store, { place, settings, except }) {
  const held = new Map();
  const open = await listAll(store, 'sale', { where: { Kind: 'Layaway' }, state: 'Open' });
  for (const layaway of open) {
    if (layaway.id === except || (layaway.Location ?? settings.Location) !== place.id) continue;
    for (const { item, qty, pieces } of layaway.Basket?.lines ?? []) held.set(item, (held.get(item) ?? ZERO).add(orZero(pieces ?? qty)));
  }
  return held;
}

/** Refuses or warns, as the shop does for stock below zero, when a sale would take goods somebody else is paying off. */
export async function heedLayaways(store, { stocked, place, settings, levels, except }) {
  if (stocked.length === 0) return;
  const held = await setAside(store, { place, settings, except });
  const wanted = new Map();
  for (const { data, item } of stocked) if (held.has(item.id)) wanted.set(item, (wanted.get(item) ?? ZERO).add(orZero(data.Qty).mul(data.Factor)));
  for (const [item, qty] of wanted) {
    const { balance } = levels.of(item, place.id);
    const aside = held.get(item.id);
    if (balance.sub(qty).cmp(0) < 0 || balance.sub(qty).cmp(aside) >= 0) continue;
    const text = `${item.Name}: ${qtyText(balance)} on hand, but ${qtyText(aside)} put aside for a layaway.`;
    if (levels.refuses) fail(text, 'qty');
    levels.warnings.push(text);
  }
}
