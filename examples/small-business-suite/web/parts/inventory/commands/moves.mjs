// Stock that moves without a sale or a delivery: opening stock, adjustments, own use, transfers and counts.
import {
  STEP_LIMIT, cmp, command, create, dec, fail, getOne, isBlank, itemsFor, listAll, nowText, orZero, qtyFrom, reasonOf, today, transition,
} from './common.mjs';
import { suggestion } from './prices.mjs';
import { bringIn, carry, noRepeats, openLevels, placeFor, stockItems, takeOut, unitCostOf } from './stock.mjs';

const TOO_MANY = 'This is too many items for one step. Save them in smaller groups.';

export function moveStep(ctx, { kind, item, location, reason, note, source, staff }) {
  return create('stockMove', ctx.id(), {
    Kind: kind, Item: item.id, Location: location, BusinessDate: today(ctx), At: nowText(ctx), Reason: reason, Note: note, SourceId: source, Staff: staff,
  });
}

const finish = (ctx, steps, levels, result) => command(ctx, steps, { ...result, warnings: levels.warnings }, TOO_MANY);

async function prepare(store, input) {
  const place = await placeFor(store, input.location);
  const items = await stockItems(store, input.lines);
  const levels = await openLevels(store, [...items.values()].map((item) => ({ item, location: place.id })));
  return { place, items, levels };
}

/** Nobody asks for the cost here, so stock that is worth nothing is let in and said out loud. */
function comeIn(levels, item, location, qty, cost, step) {
  if (cost.isZero()) levels.warnings.push(`${item.Name} came in at no cost, so it has no value until a delivery with a cost.`);
  return bringIn(levels, item, location, qty, qty.mul(cost), step);
}

/** What was on the shelves when the business started using the program: { location, lines: [{ item, qty, unitCost }] }. */
export async function enterOpeningStock(store, input, ctx) {
  const { place, items, levels } = await prepare(store, input);
  noRepeats(input.lines);
  const steps = input.lines.flatMap((line) => {
    const item = items.get(line.item);
    const level = levels.of(item, place.id);
    if (level.made) fail(`${item.Name} already has stock movements here. Use an adjustment instead.`, 'lines');
    const qty = qtyFrom(line.qty);
    return comeIn(levels, item, place.id, qty, unitCostOf(line, item, level), moveStep(ctx, { kind: 'Opening', item, location: place.id, note: input.note }));
  });
  return finish(ctx, steps, levels, { id: place.id });
}

const REASONS = ['Damaged', 'Expired', 'Lost', 'Found', 'OwnUse', 'Correction', 'Other'];

/** { location, reason, note, lines: [{ item, qty } with a minus for less, or { item, newQty }] }. */
export async function adjustStock(store, input, ctx) {
  if (!REASONS.includes(input.reason)) fail('Choose the reason.', 'reason');
  if (input.reason === 'Other' && isBlank(input.note)) fail('Write what happened.', 'note');
  const { place, items, levels } = await prepare(store, input);
  noRepeats(input.lines);
  const steps = input.lines.flatMap((line) => {
    const item = items.get(line.item);
    const level = levels.of(item, place.id);
    const change = isBlank(line.newQty) ? dec(line.qty ?? 0) : qtyFrom(line.newQty, 'newQty', { zero: true }).sub(level.balance);
    return changeSteps(levels, item, place.id, change, line, moveStep(ctx, { kind: 'Adjust', item, location: place.id, reason: input.reason, note: input.note }));
  });
  steps.push(...levels.finishLeft());
  if (steps.length === 0) fail('Nothing would change.', 'lines');
  return finish(ctx, steps, levels, { id: place.id });
}

function changeSteps(levels, item, location, change, line, step) {
  if (change.isZero()) return [];
  if (change.cmp(0) < 0) return takeOut(levels, item, location, change.neg(), step);
  return comeIn(levels, item, location, change, unitCostOf(line, item, levels.of(item, location)), step);
}

/** Taken for the business's own use or for a job: { location, lines: [{ item, qty }], note, source }. `source` is the id of the job. */
export async function issueStock(store, input, ctx) {
  const { place, items, levels } = await prepare(store, input);
  const steps = input.lines.flatMap((line) => {
    const item = items.get(line.item);
    return takeOut(levels, item, place.id, qtyFrom(line.qty), moveStep(ctx, { kind: 'Issue', item, location: place.id, note: input.note, source: input.source }));
  });
  return finish(ctx, steps, levels, { id: place.id });
}

/** Puts back what was not used, at the cost it left with: { move, qty, note }. */
export async function returnIssued(store, input, ctx) {
  const move = await getOne(store, 'stockMove', input.move, 'Choose what was taken.', 'move');
  if (move.Kind !== 'Issue') fail('Only stock that was taken for use can be put back here.', 'move');
  const back = (await listAll(store, 'stockMove', { where: { SourceId: move.id, Kind: 'IssueBack' } })).reduce((sum, row) => sum.add(row.StockQty), dec(0));
  const taken = dec(move.StockQty).neg();
  const qty = isBlank(input.qty) ? taken.sub(back) : qtyFrom(input.qty);
  if (qty.cmp(0) <= 0 || qty.add(back).cmp(taken) > 0) fail(`Only ${taken.sub(back).toString()} can still be put back.`, 'qty');
  const item = (await itemsFor(store, [move.Item])).get(move.Item);
  const levels = await openLevels(store, [{ item, location: move.Location }]);
  const step = moveStep(ctx, { kind: 'IssueBack', item, location: move.Location, note: input.note, source: move.id });
  return finish(ctx, bringIn(levels, item, move.Location, qty, dec(move.StockValue).neg().mul(qty).div(taken), step), levels, { id: step.id });
}

/** { from, to, lines: [{ item, qty }], note, staff }. Both sides are in one batch, so nothing is ever on the road and in neither place. */
export async function transferStock(store, input, ctx) {
  const [from, to] = [await placeFor(store, input.from, 'from'), await placeFor(store, input.to ?? '', 'to')];
  if (from.id === to.id) fail('Choose two different places.', 'to');
  const items = await stockItems(store, input.lines);
  const levels = await openLevels(store, [...items.values()].flatMap((item) => [{ item, location: from.id }, { item, location: to.id }]));
  const head = create('stockTransfer', ctx.id(), { From: from.id, To: to.id, BusinessDate: today(ctx), Staff: input.staff, Note: input.note });
  const steps = input.lines.flatMap((line) => {
    const item = items.get(line.item);
    const step = (kind, location) => moveStep(ctx, { kind, item, location, source: head.id });
    return carry(levels, item, from.id, to.id, qtyFrom(line.qty), step('TransferOut', from.id), step('TransferIn', to.id));
  });
  return finish(ctx, [head, ...steps], levels, { id: head.id });
}

/**
 * Writes down a count: { location, countedBy, note, lines: [{ item, counted, expected }] }. The quantity on hand is kept beside what was
 * counted, so goods sold between the count and the posting do not become a difference.
 */
export async function recordCount(store, input, ctx) {
  const { place, items, levels } = await prepare(store, input);
  noRepeats(input.lines);
  const Lines = input.lines.map((line) => ({
    Item: line.item,
    Expected: (isBlank(line.expected) ? levels.of(items.get(line.item), place.id).balance : dec(line.expected)).toNumber(),
    Counted: qtyFrom(line.counted, 'counted', { zero: true }).toNumber(),
  }));
  const step = create('stockCount', ctx.id(), { Location: place.id, BusinessDate: today(ctx), CountedBy: input.countedBy, Note: input.note, Lines });
  return command(ctx, [step], { id: step.id, differences: Lines.filter((line) => line.Expected !== line.Counted).length });
}

const differenceOf = (line) => dec(line.Counted).sub(line.Expected);

/**
 * Posts the differences of a count. A long count is posted in groups: `result.left` says how many differences are still to be
 * posted, and calling it again goes on from there. The count is marked posted together with its last group.
 */
export async function postCount(store, input, ctx) {
  const count = await openCount(store, input);
  const done = new Set((await listAll(store, 'stockMove', { where: { SourceId: count.id } })).map((move) => move.Item));
  const waiting = count.Lines.filter((line) => !differenceOf(line).isZero() && !done.has(line.Item)).sort((a, b) => cmp(a.Item, b.Item));
  const unfinished = new Set((await listAll(store, 'stockLevel', { where: { Location: count.Location }, state: 'Moving' })).map((level) => level.Item));
  const touched = count.Lines.filter((line) => waiting.includes(line) || unfinished.has(line.Item)).map((line) => line.Item);
  const items = await itemsFor(store, touched);
  const levels = await openLevels(store, touched.map((item) => ({ item: items.get(item), location: count.Location })));
  const steps = [];
  let posted = 0;
  for (const line of waiting) {
    const item = items.get(line.Item);
    const step = moveStep(ctx, { kind: 'Count', item, location: count.Location, source: count.id, staff: count.CountedBy });
    const more = changeSteps(levels, item, count.Location, differenceOf(line), {}, step);
    if (steps.length + more.length >= STEP_LIMIT) break;
    steps.push(...more);
    posted++;
  }
  const left = waiting.length - posted;
  if (left === 0) steps.push(...levels.finishLeft(), transition(count.id, 'Post'));
  return finish(ctx, steps, levels, { id: count.id, posted, left });
}

async function openCount(store, input) {
  const count = await getOne(store, 'stockCount', input.count, 'Choose the count.', 'count');
  if (count.state !== 'Open') fail('This count is already finished.', 'count');
  return count;
}

export async function cancelCount(store, input, ctx) {
  const count = await openCount(store, input);
  if ((await listAll(store, 'stockMove', { where: { SourceId: count.id } })).length > 0) fail('Part of this count is already posted. Post the rest.', 'count');
  return command(ctx, [transition(count.id, 'Cancel', { EndReason: reasonOf(input, 'cancelling the count') })], { id: count.id });
}

/**
 * A new item with its other units, tax class and opening stock. Somebody who may not set prices only suggests one, for the owner to accept:
 * { code, barcode, name, category, kind, unit, price, cost, trackStock, reorderLevel, discountEligible, vat, basicGoods, units: [{ name, factor, price, barcode }], opening: { location, qty } }.
 */
export async function addItem(store, input, ctx) {
  for (const [field, what] of [['code', 'code'], ['name', 'name'], ['unit', 'unit, such as piece or kilo']]) if (isBlank(input[field])) fail(`Write the ${what}.`, field);
  const id = ctx.id();
  const kind = input.kind ?? 'Goods';
  const maySetPrice = store.can('create', 'itemPrice');
  const step = create('item', id, {
    Code: input.code, Barcode: input.barcode, Name: input.name, Category: input.category, Kind: kind, Unit: input.unit, Price: input.price, Cost: input.cost,
    TrackStock: input.trackStock ?? kind !== 'Service', ReorderLevel: input.reorderLevel, DiscountEligible: input.discountEligible ?? false,
  });
  if (!maySetPrice) step.data.Price = null; // The server asks to see that there is none; left out is not enough.
  const steps = [step, ...(input.units ?? []).map((unit) => create('itemUnit', ctx.id(), { Item: id, Name: unit.name, Factor: unit.factor, Price: unit.price, Barcode: unit.barcode }))];
  if ((input.vat && input.vat !== 'Vatable') || input.basicGoods) steps.push(create('itemTerms', ctx.id(), { Item: id, Vat: input.vat ?? 'Vatable', BasicGoods: Boolean(input.basicGoods) }));
  if (!maySetPrice && !isBlank(input.price)) steps.push(suggestion(store, { id, unitCost: input.cost, price: input.price, staff: input.staff }, ctx));
  if (!input.opening || orZero(input.opening.qty).isZero()) return command(ctx, steps, { id });
  if (!step.data.TrackStock) fail('An item without stock cannot have opening stock.', 'opening');
  const place = await placeFor(store, input.opening.location);
  const item = { ...step.data, id };
  const levels = await openLevels(store, [{ item, location: place.id }]);
  const qty = qtyFrom(input.opening.qty, 'opening');
  const opening = comeIn(levels, item, place.id, qty, dec(input.cost ?? 0), moveStep(ctx, { kind: 'Opening', item, location: place.id }));
  return finish(ctx, [...steps, ...opening], levels, { id });
}
