// What the stock and till commands share: exact money and quantities, one id per item and place, and reading by day.
import { fail, flat, isBlank, listAll as listEverything, numberFrom, orZero, today } from '../../hotel/commands/common.mjs';
import { addDays, daysBetween, eachDay } from '../../../shell/dates.mjs';

export {
  STEP_LIMIT, ZERO, amountFrom, cmp, command, countFrom, create, dec, fail, flat, getOne, isBlank, nowText, numberFrom, orZero, peso, reasonOf,
  stored, sumOf, today, transition,
} from '../../hotel/commands/common.mjs';
export { addDays, dayOf, daysBetween, eachDay, isDay } from '../../../shell/dates.mjs';

export const has = (store, type) => Boolean(store.definition(type));

/** A list this person may not read comes back empty, and an empty list would make a report say zero. So it is refused. */
export async function listAll(store, type, query) {
  if (!store.can('read', type)) fail(`You may not see "${store.definition(type)?.displayName ?? type}". Ask the owner.`);
  return listEverything(store, type, query);
}

export const first = async (store, type) => (await listAll(store, type))[0];
export const byId = (rows) => new Map(rows.map((row) => [row.id, row]));
export const cost4 = (value) => value.round(4).toNumber();
export const qtyText = (value) => orZero(value).toString();

/** A quantity a person typed: up to four decimals, for goods sold by weight. */
export function qtyFrom(value, field = 'qty', { zero = false } = {}) {
  const qty = numberFrom(value, field, 'The quantity') ?? fail('Write the quantity.', field);
  if (!qty.eq(qty.round(4))) fail('A quantity can have only four decimals.', field);
  if (qty.cmp(0) < 0 || (!zero && qty.isZero())) fail('The quantity must be more than zero.', field);
  return qty;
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
  const rows = (await listAll(store, 'taxSetting')).filter((row) => row.EffectiveFrom <= day);
  rows.sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1));
  return rows[0] ?? fail('Set the tax rates first, in Settings.');
}

const DAYS_ASKED_ONE_BY_ONE = 45;

/** Entries of a type dated from one day to another, both included. */
export async function between(store, type, { from, to }, where = {}) {
  if (daysBetween(from, to) >= DAYS_ASKED_ONE_BY_ONE) {
    const rows = await listAll(store, type, { where });
    return Object.assign(rows.filter((row) => row.BusinessDate >= from && row.BusinessDate <= to), { capped: rows.capped });
  }
  const lists = await Promise.all(eachDay(from, to).map((BusinessDate) => listAll(store, type, { where: { ...where, BusinessDate } })));
  return Object.assign(lists.flat(), { capped: lists.some((rows) => rows.capped) });
}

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
