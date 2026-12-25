// What the stock and till commands share: exact money and quantities, one id per item and place, and reading by day.
import { amountFrom, countFrom, fail, flat, isBlank, numberFrom, orZero, today } from '../../hotel/commands/common.mjs';
import { countOf, whole } from '../../../engine/whole.mjs';
import { rateOf } from '../../shared/tax-rates.mjs';
import { addDays, dayOf, showDate } from '../../../shell/dates.mjs';

export {
  STEP_LIMIT, ZERO, amountFrom, cmp, command, countFrom, create, dec, fail, flat, getOne, isBlank, nowText, numberFrom, orZero, peso, reasonOf,
  stored, sumOf, today, transition,
} from '../../hotel/commands/common.mjs';
export { addDays, dayOf, daysBetween, eachDay, isDay } from '../../../shell/dates.mjs';

export const has = (store, type) => Boolean(store.definition(type));

/**
 * Every entry that fits, never a part of them: a list too long to be read is refused in words. A list this person may not read comes back empty, and
 * an empty list would make a report say zero. So that is refused too.
 */
export async function listAll(store, type, query, { most } = {}) {
  mustSee(store, type);
  return (await whole(store, type, query, { by: DAY_OF[type], most })).map(flat);
}

const [ASKED_ONE_BY_ONE, PAGE] = [50, 100];

/** The entries of these ids by id. They are asked for one by one, unless reading the whole list takes fewer requests. */
export async function namedBy(store, type, ids) {
  const wanted = [...new Set(ids)].filter(Boolean);
  mustSee(store, type);
  if (wanted.length > ASKED_ONE_BY_ONE && await countOf(store, type) <= wanted.length * PAGE) return byId(await listAll(store, type));
  return byId((await Promise.all(wanted.map((id) => store.get(id)))).filter(Boolean).map(flat));
}

/** What a screen or a paper shows for somebody or something that an entry names and that is not there. */
export const NOT_FOUND = 'Name not found';
export const nameFrom = (found, id, nameOf = (row) => row.Name) => (!id ? '' : found.has(id) ? nameOf(found.get(id)) : NOT_FOUND);

/** The day of an entry, where it is not called BusinessDate. */
const DAY_OF = { purchaseOrder: 'OrderDate', auditNote: 'At' };

/** The newest that fit, `limit` of them at most, for a look and never for a sum. */
export async function listNewest(store, type, query) {
  mustSee(store, type);
  const rows = await store.list(type, query);
  return Object.assign(rows.map(flat), { capped: rows.capped });
}

function mustSee(store, type) {
  if (!store.can('read', type)) fail(`You may not see "${store.definition(type)?.displayName ?? type}". Ask the owner.`);
}

export const first = async (store, type) => (await listAll(store, type))[0];
export const byId = (rows) => new Map(rows.map((row) => [row.id, row]));
export const cost4 = (value) => value.round(4).toNumber();
export const qtyText = (value) => orZero(value).toString();

/** The highest values the server takes. A line of a paper stays below what a place can hold. */
export const MOST = { price: 10_000_000, qty: 1_000_000, stock: 100_000_000, paid: 100_000_000, percent: 100_000, days: 3650 };

export function notMore(value, most, name, field) {
  if (value.cmp(most) > 0) fail(`${name} cannot be more than ${Number(most).toLocaleString('en-US')}.`, field);
  return value;
}

/** What a person typed for a cost, null when nothing was. */
export function costFrom(value, field = 'cost') {
  const cost = numberFrom(value, field, 'The cost');
  if (cost?.cmp(0) < 0) fail('A cost cannot be below zero.', field);
  return cost && notMore(cost, MOST.price, 'The cost', field);
}

/** A cost that is kept as it was typed, so it is not rounded. */
export function exactCostFrom(value, field = 'cost') {
  const cost = costFrom(value, field);
  if (cost && !cost.eq(cost.round(4))) fail('The cost can have only four decimals.', field);
  return cost;
}

export function priceFrom(value, field = 'price') {
  const price = amountFrom(value, field, 'The price');
  if (price?.cmp(0) < 0) fail('A price cannot be below zero.', field);
  return price && notMore(price, MOST.price, 'The price', field);
}

/** Days to pay, 0 when nothing was typed. */
export function daysFrom(value, field = 'termsDays') {
  const days = countFrom(value, field, 'The days to pay') ?? 0;
  if (days < 0) fail('The days to pay cannot be below zero.', field);
  return notMore(orZero(days), MOST.days, 'The days to pay', field).toNumber();
}

/** A quantity a person typed: up to four decimals, for goods sold by weight. */
export function qtyFrom(value, field = 'qty', { zero = false, most = MOST.qty } = {}) {
  const qty = numberFrom(value, field, 'The quantity') ?? fail('Write the quantity.', field);
  if (!qty.eq(qty.round(4))) fail('A quantity can have only four decimals.', field);
  if (qty.cmp(0) < 0 || (!zero && qty.isZero())) fail('The quantity must be more than zero.', field);
  return notMore(qty, most, 'The quantity', field);
}

/**
 * The part of an amount that goes with `now` more of `qty`, after `before` were already taken. Taking everything in
 * several parts gives the whole amount to the centavo.
 */
export function shareOf(amount, qty, before, now) {
  const upTo = (count) => orZero(amount).mul(count).div(qty).round(2);
  return upTo(orZero(before).add(now)).sub(upTo(orZero(before)));
}

/** The unit price with four decimals that gives this amount for this quantity. */
export function unitFor(amount, qty) {
  const unit = amount.div(qty).round(4);
  if (!unit.mul(qty).round(2).eq(amount)) fail('This quantity is too large to return at once. Return it in smaller parts.', 'qty');
  return unit.toNumber();
}

/** The rates in force on a day. Nothing is sold or bought without them, because a line keeps the rates it was made with. */
export async function taxOn(store, day) {
  return rateOf(await listAll(store, 'taxSetting'), day) ?? fail('Set the tax rates first, in Setup, Tax and discounts.');
}

/** Entries of a type dated from one day to another, both included. */
export const between = (store, type, { from, to }, where = {}) => listAll(store, type, { where: { BusinessDate: from === to ? from : { gte: from, lte: to }, ...where } });

export async function itemsFor(store, ids) {
  const unique = [...new Set(ids)];
  const rows = await Promise.all(unique.map((id) => (id ? store.get(id) : null)));
  return new Map(rows.map((entry, index) => {
    if (!entry || entry.type !== 'item') fail('Choose an item from the list.', 'item');
    return [unique[index], flat(entry)];
  }));
}

/** The unit named, as { name, factor, price }: the item's own unit, or another one that holds several of it. */
export async function unitOf(store, item, wanted) {
  if (isBlank(wanted) || wanted === item.Unit) return { name: item.Unit, factor: 1, price: item.Price };
  const units = await listAll(store, 'itemUnit', { where: { Item: item.id } });
  const unit = units.find((row) => row.id === wanted || row.Name === wanted) ?? fail(`${item.Name} is not sold or bought by "${wanted}".`, 'unit');
  return { name: unit.Name, factor: unit.Factor, price: unit.Price };
}

export const monthOf = (day) => day.slice(0, 7);

/**
 * For a command that writes the day of a stock entry. A device that is known to be on another day than the server says so before anything is saved, and
 * goods are never dated ahead, also when the open shift is that of tomorrow.
 */
export const onItsDay = (command) => async (store, input, ctx) => {
  const day = dayOf(ctx.now);
  const real = dayOf(new Date(new Date(ctx.now).getTime() - (store.clockAhead ?? 0)));
  if (day !== real) fail(`The clock of this device is wrong: it says ${showDate(day, 'plain')}, and it is ${showDate(real, 'plain')}. Set its date and time to automatic, open the suite again, then save once more.`);
  return command(store, input, today(ctx) > day ? { ...ctx, businessDate: day } : ctx);
};

export const dueAfter = (ctx, days) => addDays(today(ctx), Number(days ?? 0));

/**
 * One id for an item in a place, so its level is read without a search and two devices that make it at the same time
 * make the same one. The hash is not for secrecy: crypto.subtle is missing on a plain http address in a shop.
 */
export function levelId(item, location) {
  const words = [0xdeadbeef, 0x41c6ce57, 0x9e3779b9, 0x6a09e667];
  for (const char of `${item}|${location}`.toLowerCase()) {
    const code = char.charCodeAt(0);
    for (let i = 0; i < 4; i++) words[i] = Math.imul(words[i] ^ code ^ words[(i + 3) % 4], [2654435761, 1597334677, 3266489909, 668265263][i]) ^ (words[i] >>> 15);
  }
  const hex = words.map((word) => (word >>> 0).toString(16).padStart(8, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-8${hex.slice(13, 16)}-a${hex.slice(17, 20)}-${hex.slice(20, 32)}`;
}
