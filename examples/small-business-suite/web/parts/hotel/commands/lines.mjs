// Charges are never edited. A charge of today or later is voided; one of a finished day gets a line that takes it back.
import { create, dayText, dec, fail, later, orZero, stored, today, transition } from './common.mjs';
import { DISCOUNT_FIELDS, lawAt } from './discounts.mjs';
import { linesOf } from './history.mjs';
import { taxFields } from './tax.mjs';

export const TAX_FIELDS = ['TaxSetting', 'PriceIncludesVat', 'VatRate', 'ServiceRate'];
const FACTS = ['Booking', 'Kind', 'Description', 'Room', 'RoomNight', 'Item', 'Package', 'Night', 'Qty', 'UnitPrice', 'TakenFrom', 'ExemptBack'];

const pick = (row, names) => Object.fromEntries(names.filter((name) => row[name] !== undefined && row[name] !== null).map((name) => [name, row[name]]));

/** What a new line keeps when it takes the place of this one: everything that is typed, nothing that is worked out. */
export const lineFacts = (line) => pick(line, [...FACTS, ...TAX_FIELDS, ...DISCOUNT_FIELDS]);

// The line that takes another one back has an id made from it. The store refuses an id twice, so two people cannot both
// reverse the same charge, and the pair can be found from either side.
const MARK = 0x5bd1e995;
export const mirrorId = (id) => `${((parseInt(id.slice(0, 8), 16) ^ MARK) >>> 0).toString(16).padStart(8, '0')}${id.slice(8)}`;

export const isReversal = (line) => dec(line.Qty).cmp(0) < 0;
export const reversedIds = (lines) => new Set(lines.filter(isReversal).map((line) => mirrorId(line.id)));

/** The charges that still stand: neither taken back nor taking something back. */
export function standing(lines) {
  const gone = reversedIds(lines);
  return lines.filter((line) => !isReversal(line) && !gone.has(line.id));
}

export function reversalData(line, ctx, reason) {
  const facts = lineFacts(line);
  const own = !orZero(line.OtherDiscount).isZero();
  // The formulas take a promo off amounts above zero only, so the price after the promo is what gets taken back.
  const price = own ? { Qty: -1, UnitPrice: stored(line.RestDue) } : { Qty: dec(line.Qty).neg().toNumber() };
  return {
    ...facts, ...price, PercentOff: null, AmountOff: null, TakesBack: line.id, BusinessDate: today(ctx), MadeOn: today(ctx), Shift: ctx.shift,
    Description: `Taken back: ${line.Description}, ${dayText(line.Night ?? line.BusinessDate)} (${reason})`,
  };
}

export const isFinished = (line, ctx) => line.BusinessDate < today(ctx);

/** The steps that make a charge count for nothing from today on. */
export function undoLine(line, ctx, reason) {
  if (isReversal(line)) fail('This line already takes another one back. Post a new charge instead.', 'line');
  if (line.state !== 'Posted') fail('This charge was already voided.', 'line');
  linesOf(ctx).set(line.id, line);
  return isFinished(line, ctx)
    ? [lineStep(mirrorId(line.id), reversalData(line, ctx, reason))]
    : [transition(line.id, 'Void', { VoidReason: reason, EndedOn: today(ctx) })];
}

/** The day a new line belongs to: the night itself, or today when that night is over. */
export const postingDay = (night, ctx) => later(night, today(ctx));

const lineStep = (id, data) => create('folioLine', id, { ...data, Key: id });
export const newLine = (ctx, data) => lineStep(ctx.id(), { DiscountKind: 'None', ...data, MadeOn: today(ctx), Shift: ctx.shift });

/** Charges for a later day that the guests are not here for any more, in words. They stay on the bill until somebody takes them off. */
export const strayCharges = (lines, nights, ctx) => standing(lines).filter((line) => !line.RoomNight && line.BusinessDate > today(ctx) && !nights.some((night) => night.Night === line.BusinessDate))
  .map((line) => `${line.Description} is still on the bill for ${dayText(line.BusinessDate)}. Void it, or charge it for another day.`);

/** What a line keeps when it follows another one: its price and discount need no approval a second time. */
export function following(line, ctx) {
  linesOf(ctx).set(line.id, line);
  return { ...lineFacts(line), BasedOn: line.id };
}

/** A line that takes the place of another: same day when that day is still open, otherwise today, with the old line's VAT rates. */
export const replacement = (line, ctx, changes) => newLine(ctx, { ...following(line, ctx), Replaces: line.id, BusinessDate: postingDay(line.BusinessDate, ctx), ...changes });

/** The same charge at the tax and discount rates of its own day, also when it follows a charge of another day. */
export function withRates(data, tax) {
  const now = tax.on(data.BusinessDate);
  return lawAt({ ...data, ...taxFields(now) }, tax.of(data.TaxSetting), now);
}
