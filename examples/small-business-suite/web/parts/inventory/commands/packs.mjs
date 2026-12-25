// Packs and what is inside them: a case that is sold whole and also opened to sell by the piece. The pack and the piece are two items, each with its own
// stock. For goods that are only bought by the case and sold by the piece, one item with another unit is enough and nothing has to be opened.
import { MOST, command, countFrom, create, dec, fail, getOne, isBlank, itemsFor, listAll, notMore, nowText, qtyFrom, qtyText, today } from './common.mjs';
import { moveStep } from './moves.mjs';
import { convert, openLevels, placeFor } from './stock.mjs';

/** Says what is inside a pack: { item, holds, factor }, such as a case, the bottle and 24. */
export async function addPack(store, input, ctx) {
  const items = await itemsFor(store, [input.item, input.holds]);
  if (input.item === input.holds) fail('A pack cannot hold itself. Choose the item that is inside.', 'holds');
  for (const item of items.values()) if (!item.TrackStock) fail(`${item.Name} has no stock to move. Turn on "Track stock" for it first.`, 'item');
  const known = await listAll(store, 'itemPack', { where: { Item: input.item } });
  if (known.length > 0) fail(`${items.get(input.item).Name} is already set up as a pack.`, 'item');
  const step = create('itemPack', ctx.id(), { Item: input.item, Holds: input.holds, Factor: qtyFrom(input.factor, 'factor').toNumber() });
  return command(ctx, [step], { id: step.id });
}

/** { pack, packs, location, staff, note }. The pieces take over the value of the packs, so the stock is worth the same as before. */
export async function openPack(store, input, ctx) {
  const pack = await loadPack(store, input.pack);
  const packs = wholePacks(input.packs);
  return change(store, input, ctx, { pack, way: 'Open', packs, from: pack.item, out: packs, to: pack.inside, made: packs.mul(pack.Factor), transition: 'Unpack' });
}

/** { pack, packs or pieces, location, staff, note }: loose pieces put back in a pack. The pieces must fill whole packs. */
export async function makePack(store, input, ctx) {
  const pack = await loadPack(store, input.pack);
  const packs = isBlank(input.pieces) ? wholePacks(input.packs) : filledBy(pack, qtyFrom(input.pieces, 'pieces', { most: MOST.stock }));
  return change(store, input, ctx, { pack, way: 'Make', packs, from: pack.inside, out: packs.mul(pack.Factor), to: pack.item, made: packs, transition: 'Repack' });
}

async function loadPack(store, id) {
  const pack = await getOne(store, 'itemPack', id, 'Choose the pack.', 'pack');
  if (pack.Inactive) fail('This pack is no longer used.', 'pack');
  const items = await itemsFor(store, [pack.Item, pack.Holds]);
  return { ...pack, item: items.get(pack.Item), inside: items.get(pack.Holds) };
}

function wholePacks(value) {
  const packs = dec(countFrom(value, 'packs', 'The number of packs') || fail('Write how many packs.', 'packs'));
  if (packs.cmp(0) < 0) fail('The number of packs must be more than zero.', 'packs');
  return notMore(packs, MOST.qty, 'The number of packs', 'packs');
}

function filledBy({ item, inside, Factor }, pieces) {
  const packs = pieces.div(Factor).round(0);
  if (packs.isZero() || !packs.mul(Factor).eq(pieces)) fail(`${qtyText(pieces)} ${inside.Unit} does not fill whole packs. ${item.Name} holds ${qtyText(Factor)}.`, 'pieces');
  return packs;
}

async function change(store, input, ctx, { pack, way, packs, from, out, to, made, transition }) {
  const place = await placeFor(store, input.location);
  const levels = await openLevels(store, [from, to].map((item) => ({ item, location: place.id })));
  const { balance } = levels.of(from, place.id);
  if (balance.cmp(out) < 0) fail(`${from.Name}: ${qtyText(balance)} on hand, ${qtyText(out)} needed.`, input.pieces === undefined ? 'packs' : 'pieces');
  const head = create('stockConversion', ctx.id(), { Pack: pack.id, Way: way, Packs: packs.toNumber(), Location: place.id, BusinessDate: today(ctx), At: nowText(ctx), Staff: input.staff, Note: input.note });
  const step = (kind, item) => moveStep(ctx, { kind, item, location: place.id, source: head.id, staff: input.staff });
  const steps = convert(levels, { from, to, location: place.id, out, made, pack: pack.id, transition }, step('ConvertOut', from), step('ConvertIn', to));
  return command(ctx, [head, ...steps], { id: head.id, packs: packs.toNumber(), pieces: packs.mul(pack.Factor).toNumber(), warnings: levels.warnings });
}
