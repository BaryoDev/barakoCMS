// Turns what is on the ticket into sale lines. Which discount applies is decided here; what a line then costs is worked out by the
// formulas of the line itself (store.preview), the same ones the server runs.
import {
  ZERO, addDays, dec, fail, first, isBlank, itemsFor, listAll, numberFrom, orZero, peso, qtyFrom, stored, sumOf, taxOn, today, unitOf,
} from '../../inventory/commands/common.mjs';

export const STATUTORY = ['Senior', 'PWD', 'Athlete'];
const isStatutory = (kind) => STATUTORY.includes(kind);

export const shopSettings = async (store) => (await first(store, 'shopSetting')) ?? {};

/** The Monday of the week. The weekly amount for basic goods starts again on it. */
export const weekOf = (day) => addDays(day, -((new Date(`${day}T00:00:00Z`).getUTCDay() + 6) % 7));

/**
 * input: { lines: [{ item, unit, qty, price, priceReason, percentOff, amountOff }], approvedBy,
 *          discount: { kind: 'Senior'|'PWD'|'Athlete', id, name, usedElsewhere } or { kind: 'Promo'|'Manual', percentOff, amountOff, reason } }
 * gives { lines: [{ data, item, shown }], total, basic: { id, week, amount } or null, warnings }.
 */
export async function priceTicket(store, input, ctx) {
  if (!input.lines?.length) fail('Add at least one item.', 'lines');
  const day = today(ctx);
  const [tax, settings, terms, items] = await Promise.all([
    taxOn(store, day), shopSettings(store), listAll(store, 'itemTerms'), itemsFor(store, input.lines.map((line) => line.item)),
  ]);
  const context = { store, input, day, tax, settings, items, terms: new Map(terms.map((row) => [row.Item, row])), warnings: [] };
  const priced = [];
  for (const line of input.lines) priced.push(await plainLine(context, line));
  const discount = checkedDiscount(context);
  const basic = discount ? await applyDiscount(context, priced, discount) : null;
  const lines = priced.map(({ data, item }) => ({ data, item, shown: store.preview('saleLine', data) }));
  return { lines, total: sumOf(lines.map((line) => line.shown), 'LineTotal'), basic, warnings: context.warnings };
}

async function plainLine({ store, input, tax, items, terms, day }, line) {
  const item = items.get(line.item);
  if (item.Inactive) fail(`${item.Name} is no longer sold.`, 'lines');
  const found = await unitOf(store, item, line.unit);
  const unit = isBlank(line.keptPrice) ? found : { ...found, price: line.keptPrice };
  const price = isBlank(line.price) ? unit.price : numberFrom(line.price, 'price', 'The price')?.toNumber();
  if (isBlank(price)) fail(`${item.Name} has no price.`, 'price');
  if (price < 0) fail('A price cannot be below zero.', 'price');
  const vatClass = terms.get(item.id)?.Vat ?? 'Vatable';
  const lowered = !isBlank(unit.price) && dec(price).cmp(unit.price) < 0;
  const own = !isBlank(line.percentOff) || !isBlank(line.amountOff);
  if (lowered && isBlank(line.priceReason)) fail(`Say why ${item.Name} is sold below its price of ${peso(unit.price)}.`, 'priceReason');
  if ((lowered || own) && !input.approvedBy) fail('A lower price needs someone who approves it.', 'approvedBy');
  const data = {
    Item: item.id, Description: item.Name, Category: item.Category, Unit: unit.name, Factor: unit.factor, BusinessDate: day, Qty: qtyFrom(line.qty).toNumber(),
    UnitPrice: price, ListPrice: unit.price, PriceReason: line.priceReason, ApprovedBy: lowered || own ? input.approvedBy : undefined, VatClass: vatClass,
    PriceIncludesVat: tax.PricesIncludeVat, VatRate: tax.VatRegistered && vatClass === 'Vatable' ? tax.VatRate : 0, DiscountKind: own ? 'Promo' : 'None',
    PercentOff: line.percentOff, AmountOff: line.amountOff, UnitCost: item.TrackStock ? undefined : orZero(item.Cost).toNumber(),
  };
  return { data, item, basicGoods: Boolean(terms.get(item.id)?.BasicGoods) };
}

function checkedDiscount({ input }) {
  const { discount } = input;
  if (!discount || discount.kind === 'None') return null;
  if (isStatutory(discount.kind)) {
    if (isBlank(discount.id)) fail('Write the ID number.', 'id');
    return { ...discount, id: String(discount.id).trim().toUpperCase() };
  }
  if (!['Promo', 'Manual'].includes(discount.kind)) fail('This discount is not set up for the till.', 'discount');
  if (isBlank(discount.percentOff) === isBlank(discount.amountOff)) fail('Write a percent or an amount, not both.', 'discount');
  if (!input.approvedBy) fail('This discount needs someone who approves it.', 'approvedBy');
  if (isBlank(discount.reason)) fail('Write the reason for the discount.', 'reason');
  return discount;
}

const applyDiscount = (context, priced, discount) => (isStatutory(discount.kind) ? statutory(context, priced, discount) : wholeTicket(context, priced, discount));

function wholeTicket({ store, input }, priced, { kind, percentOff, amountOff, reason }) {
  if (priced.some(({ data }) => data.DiscountKind !== 'None')) fail('Give a discount on the lines or on the whole ticket, not both.', 'discount');
  const common = { DiscountKind: kind, PriceReason: reason, ApprovedBy: input.approvedBy };
  if (!isBlank(percentOff)) {
    for (const { data } of priced) Object.assign(data, common, { PercentOff: percentOff });
    return null;
  }
  const gross = priced.map(({ data }) => dec(store.preview('saleLine', data).Gross));
  const total = sumOf(gross, (value) => value);
  if (dec(amountOff).cmp(total) > 0) fail('The discount is more than the ticket.', 'discount');
  let seen = ZERO;
  let given = ZERO;
  priced.forEach(({ data }, index) => {
    seen = seen.add(gross[index]);
    const upTo = total.isZero() ? ZERO : dec(amountOff).mul(seen).div(total).round(2);
    Object.assign(data, common, { AmountOff: upTo.sub(given).toNumber() });
    given = upTo;
  });
  return null;
}

/**
 * Senior, PWD or athlete. An item marked for the full discount gets it and, for a senior or PWD, is sold without VAT. A basic necessity gets the
 * smaller discount with VAT left in, up to the weekly amount. The law gives this or a promo, whichever is lower for the customer.
 */
async function statutory(context, priced, discount) {
  const { store, day, settings, warnings } = context;
  const week = weekOf(day);
  let left = await basicLeft(store, settings, discount, week);
  let covered = ZERO;
  const kinds = new Set();
  for (const line of priced) {
    const { data, item } = line;
    const full = { ...withoutPromo(data), DiscountIds: discount.id, DiscountNames: discount.name, DiscountKind: discount.kind };
    if (item.DiscountEligible) {
      line.data = better(store, data, { ...full, ...fullDiscount(context, discount, data) });
    } else if (line.basicGoods && discount.kind !== 'Athlete' && left.cmp(0) > 0) {
      const gross = dec(store.preview('saleLine', full).Gross);
      const part = gross.cmp(left) < 0 ? gross : left;
      line.data = better(store, data, { ...full, BasicCovered: part.toNumber(), AmountOff: part.mul(settings.BasicRate).round(2).toNumber() });
      if (line.data === data) continue;
      kinds.add(item.id);
      covered = covered.add(part);
      left = left.sub(part);
    }
  }
  if (!priced.some(({ data }) => data.DiscountKind === discount.kind)) warnings.push('Nothing on this ticket has this discount.');
  if (covered.isZero()) return null;
  if (left.isZero()) {
    warnings.push(`The weekly amount of ${peso(settings.BasicWeeklyCap)} for basic goods is used up.`);
    if (kinds.size < (settings.BasicKinds ?? 0)) warnings.push(`Using all of it should cover at least ${settings.BasicKinds} kinds of goods. This ticket has ${kinds.size}.`);
  }
  return { id: discount.id, week, amount: covered };
}

function withoutPromo(data) {
  const { PercentOff, AmountOff, PriceReason, ApprovedBy, ...rest } = data;
  return { ...rest, UnitPrice: data.ListPrice ?? data.UnitPrice };
}

/** Goods at a till are for the one person who shows the ID. A shared meal belongs on a bill that counts its people. */
function fullDiscount({ tax }, { kind }, { VatRate }) {
  return { DiscountRate: kind === 'PWD' ? tax.PwdRate : tax.SeniorRate, RemovesVat: kind !== 'Athlete' && VatRate > 0, People: 1, Entitled: 1 };
}

const better = (store, promo, statute) => (dec(store.preview('saleLine', statute).LineTotal).cmp(store.preview('saleLine', promo).LineTotal) <= 0 ? statute : promo);

async function basicLeft(store, settings, discount, week) {
  if (!settings.BasicRate || !settings.BasicWeeklyCap) return ZERO;
  const used = sumOf(await listAll(store, 'basicGoodsUse', { where: { IdNumber: discount.id, Week: week }, state: 'Counted' }), 'Amount');
  const left = dec(settings.BasicWeeklyCap).sub(used).sub(orZero(discount.usedElsewhere));
  return left.cmp(0) > 0 ? left : ZERO;
}

/** The ticket worked out for the screen, with nothing saved: { lines, totals, warnings }. */
export async function quote(store, input, ctx) {
  const priced = await priceTicket(store, input, ctx);
  const shown = priced.lines.map(({ shown: line }) => line);
  const total = (field) => stored(sumOf(shown, field));
  return {
    lines: shown, warnings: priced.warnings,
    totals: {
      gross: total('Gross'), statutoryDiscount: stored(sumOf(shown.filter((line) => isStatutory(line.DiscountKind)), discountOf)),
      otherDiscount: stored(sumOf(shown.filter((line) => !isStatutory(line.DiscountKind)), discountOf)), lessVat: total('LessVat'), vat: total('VatAmount'), total: stored(priced.total),
    },
  };
}

/** What the customer was given on a line, the VAT taken off left out. A returned line takes it back. */
export const discountOf = (line) => orZero(line.StatutoryDiscount).add(orZero(line.OtherDiscount)).sub(orZero(line.DiscountBack));
