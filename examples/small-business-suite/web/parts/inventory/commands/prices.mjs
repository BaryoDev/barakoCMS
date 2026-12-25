// The selling price of an item or of one of its other units, from the cost and a mark-up or typed. Each change is kept with the cost of that day, so the
// history of a price can always be read back.
import { MOST, command, create, dec, exactCostFrom, fail, getOne, isBlank, notMore, nowText, numberFrom, priceFrom, today, transition } from './common.mjs';

/** The price and the true mark-up of a cost with either a mark-up or a price: { cost, markup } or { cost, price }. For showing while typing. */
export function workPrice(store, input) {
  return shown(store.preview('itemPrice', figuresOf(input, input.cost)));
}

const shown = ({ Cost, Price, Markup }) => ({ cost: Cost, price: Price, markup: dec(Cost).isZero() ? null : Markup });

function figuresOf(input, cost) {
  const [markup, PriceTyped] = [numberFrom(input.markup, 'markup', 'The mark-up'), priceFrom(input.price)?.toNumber()];
  const MarkupAsked = markup && notMore(markup, MOST.percent, 'The mark-up', 'markup').toNumber();
  const Cost = exactCostFrom(cost)?.toNumber() ?? 0;
  if (isBlank(MarkupAsked) && isBlank(PriceTyped)) fail('Give the mark-up or the price.', 'price');
  if (!isBlank(MarkupAsked) && !isBlank(PriceTyped)) fail('Give the mark-up or the price, not both.', 'price');
  if (MarkupAsked < 0) fail('A mark-up cannot be below zero.', 'markup');
  if (!isBlank(MarkupAsked) && Cost === 0) fail('Write the cost first. A mark-up is a percent of the cost.', 'cost');
  if (markup) notMore(dec(Cost).mul(markup.add(100)).div(100).round(2), MOST.price, 'The price', 'markup');
  return { Cost, MarkupAsked, PriceTyped };
}

/** What the price is for, and what the cost of it is now. The cost of another unit is the cost of what it holds. */
async function pricedThing(store, input) {
  const item = await getOne(store, 'item', input.item, 'Choose the item.', 'item');
  const unit = isBlank(input.unit) ? null : await getOne(store, 'itemUnit', input.unit, 'Choose the unit.', 'unit');
  if (unit && unit.Item !== item.id) fail('That unit belongs to another item.', 'unit');
  if (unit && !isBlank(input.cost)) fail(`The cost of a ${unit.Name} comes from the cost of the item. Change it there.`, 'cost');
  return { item, unit, costNow: unit ? dec(item.Cost ?? 0).mul(unit.Factor).round(4).toNumber() : item.Cost };
}

const whenAndWho = (input, ctx) => ({ BusinessDate: today(ctx), At: nowText(ctx), Staff: input.staff, Reason: input.reason });

/** The step that suggests a price for an item: { id, unit, unitCost, markup or price, staff, reason }. */
export const suggestion = (store, input, ctx) => create('priceSuggestion', ctx.id(), { Item: input.id, Unit: input.unit, ...figuresOf(input, input.unitCost), ...whenAndWho(input, ctx) });

/** The same input as setPrice. Nothing changes until the owner or a supervisor accepts it. */
export async function suggestPrice(store, input, ctx) {
  const { item, unit, costNow } = await pricedThing(store, input);
  const step = suggestion(store, { ...input, id: item.id, unit: unit?.id, unitCost: isBlank(input.cost) ? costNow : input.cost }, ctx);
  return command(ctx, [step], { id: step.id, ...shown(store.preview('priceSuggestion', step.data)) });
}

const openSuggestion = async (store, id) => {
  const asked = await getOne(store, 'priceSuggestion', id, 'Choose the suggested price.', 'suggestion');
  if (asked.state !== 'Open') fail('This suggestion was already answered.', 'suggestion');
  return asked;
};

/** { suggestion, reason, staff }. */
export async function declinePrice(store, input, ctx) {
  const asked = await openSuggestion(store, input.suggestion);
  return command(ctx, [transition(asked.id, 'Decline', { DecidedBy: input.staff, EndReason: input.reason })], { id: asked.id });
}

/** What setPrice is asked when a suggestion is accepted: its price as it was shown. The cost on the item may be newer, so that one stays when there is one. */
async function fromSuggestion(store, input) {
  const asked = await openSuggestion(store, input.suggestion);
  return { item: asked.Item, unit: asked.Unit, costThen: asked.Unit ? undefined : asked.Cost, price: asked.Price, staff: input.staff, reason: input.reason ?? asked.Reason };
}

/**
 * { item, unit, cost, markup or price, staff, reason }, or { suggestion, staff } to accept one. `unit` is the id of another unit of the item. Without
 * `cost` the one on the item is used. A batch cannot edit an entry, so result.update is what to save afterwards: store.update(update.id, update.data).
 */
export async function setPrice(store, input, ctx) {
  const wanted = isBlank(input.suggestion) ? input : await fromSuggestion(store, input);
  const { item, unit, costNow } = await pricedThing(store, wanted);
  const step = create('itemPrice', ctx.id(), {
    Item: item.id, Unit: unit?.id, ...figuresOf(wanted, isBlank(wanted.cost) ? costNow ?? wanted.costThen : wanted.cost), PriceBefore: (unit ?? item).Price, CostBefore: costNow, ...whenAndWho(wanted, ctx),
  });
  const { price, markup, cost } = shown(store.preview('itemPrice', step.data));
  const { id, state, createdAt, ...data } = unit ?? item;
  const answered = wanted === input ? [] : [transition(input.suggestion, 'Accept', { DecidedBy: input.staff })];
  return command(ctx, [step, ...answered], { id: step.id, price, markup, cost, update: { id, data: { ...data, Price: price, ...(!unit && { Cost: cost }) } } });
}
