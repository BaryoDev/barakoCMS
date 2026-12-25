// What the commands of the books and of construction share: exact money, dates, steps, and errors a person can act on.
import { dec } from '../../../engine/decimal.mjs';
import { CommandError } from '../../../engine/errors.mjs';
import { dayOf, isDay, showDate } from '../../../shell/dates.mjs';
import { rateOf } from '../../shared/tax-rates.mjs';
import { ZERO, amount, compare, monthOf } from '../ledger.mjs';

export { CommandError, ZERO, amount, compare, dec, monthOf };

const STEP_LIMIT = 100;

export const fail = (message, field) => { throw new CommandError(message, { field }); };
export const isBlank = (value) => value === undefined || value === null || (typeof value === 'string' && value.trim() === '');
export const cents = (value) => amount(value).round(2).toNumber();
export const textOf = (value) => String(value ?? '').trim();
export const needText = (value, message, field) => textOf(value) || fail(message, field);

export const create = (contentType, id, data) => ({ op: 'create', contentType, id, data: withoutBlanks(data) });
export const transition = (id, name, data = {}) => ({ op: 'transition', id, transition: name, data: withoutBlanks(data) });
const withoutBlanks = (data) => Object.fromEntries(Object.entries(data).filter(([, value]) => !isBlank(value)));

export function command(ctx, input, steps, result, tooMany = 'This is too much for one step. Do it in smaller parts.') {
  if (steps.length === 0) fail('There is nothing to post.');
  if (steps.length > STEP_LIMIT) fail(tooMany);
  return { steps, key: input?.key ?? ctx.id(), result: { warnings: [], ...result } };
}

/** A number a person typed, null when nothing was. */
export function numberFrom(value, field, name = 'The amount') {
  if (isBlank(value)) return null;
  try {
    return dec(typeof value === 'string' ? value.replaceAll(',', '').trim() : value);
  } catch {
    return fail(`${name} is not a number.`, field);
  }
}

export function moneyFrom(value, field, name = 'The amount') {
  const found = numberFrom(value, field, name) ?? ZERO;
  if (!found.eq(found.round(2))) fail(`${name} can have only two decimals.`, field);
  if (found.cmp(ZERO) < 0) fail(`${name} cannot be below zero.`, field);
  return found;
}

export function amountAboveZero(value, field = 'amount', name = 'The amount') {
  const found = moneyFrom(value, field, name);
  if (found.isZero()) fail(`${name} must be above zero.`, field);
  return found;
}

/** A share between 0 and 1, so 0.1 for ten percent. */
export function rateFrom(value, field, name) {
  const rate = numberFrom(value, field, name) ?? ZERO;
  if (rate.cmp(ZERO) < 0 || rate.cmp(dec(1)) > 0) fail(`${name} must be from 0 to 100 percent.`, field);
  return rate.toNumber();
}

/** The tax setting in force on a date, or null. */
export const taxOn = async (store, date) => rateOf((await store.list('taxSetting')).map(({ id, data }) => ({ ...data, id })), date);

/** The id of the tax setting that lets this business claim VAT on a date. The server checks the setting an entry names. */
export async function vatClaimOn(store, date, field) {
  const tax = await taxOn(store, date);
  return tax?.VatRegistered ? tax.id : fail(`This business is not registered for VAT on ${showDate(date)}, so no VAT can be claimed. The whole amount is the cost.`, field);
}

export async function find(store, type, id, message, field) {
  const entry = id ? await store.get(id) : null;
  if (!entry || String(entry.type).toLowerCase() !== type.toLowerCase()) fail(message, field);
  return entry;
}

/** The date an entry gets: the one asked for, else the business date. A closed month is refused here with the way out. */
export async function openDate(store, input, ctx, field = 'date') {
  const date = input.date ?? ctx.businessDate;
  if (!isDay(date)) fail('Choose the date.', field);
  return inOpenMonth(store, date, field);
}

/** After midnight the clock is a day ahead of a shift that is still open. */
const isToCome = (ctx, date) => date > ctx.businessDate && date > dayOf(ctx.now);

/** The date of what is written in the books themselves: what is still to come has no entry. */
export async function pastDate(store, input, ctx, field = 'date') {
  if (isDay(input.date) && isToCome(ctx, input.date)) fail(`${showDate(input.date)} is still to come. Look at the year too.`, field);
  return openDate(store, input, ctx, field);
}

/** Whether an entry has a date that can no longer be given: an earlier edition took days that do not exist or are still to come. */
export const hasWrongDate = (ctx, date) => !isDay(date) || isToCome(ctx, date);

/** The date of what takes an entry back. One with a wrong date is taken back on that same date, so that no report shows either of them alone. */
export const dateToUndo = (store, date, input, ctx) => (hasWrongDate(ctx, date) ? inOpenMonth(store, date) : pastDate(store, input, ctx));

async function inOpenMonth(store, date, field = 'date') {
  const month = monthOf(date);
  const closed = (await store.list('periodClose', { state: 'Closed' })).map(({ data }) => data.Period).sort(compare);
  if (closed.includes(month)) fail(`The month ${month} is closed. Use a date in an open month, or reopen the month first.`, field);
  if (closed.at(-1) > month) fail(`The month ${closed.at(-1)} is closed already, and ${month} comes before it. Use a date in an open month, or reopen the later months first.`, field);
  return date;
}

export const dated = (date) => ({ BusinessDate: date, Period: monthOf(date) });
