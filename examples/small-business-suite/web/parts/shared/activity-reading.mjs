// How the activity report reads the store: each kind of entry for some days, and the ones they name once.
import { whole } from '../../engine/whole.mjs';
import { addDays, dayOf } from '../hotel/commands/common.mjs';

const flat = (entry) => ({
  ...entry.data, id: entry.id, state: entry.state, createdAt: entry.createdAt, updatedAt: entry.updatedAt, madeBy: entry.createdBy, by: entry.lastModifiedBy, byName: entry.lastModifiedByName ?? '',
});

export const count = (n, one) => `${n} ${one}${n === 1 ? '' : 's'}`;
export const numbered = (names) => (names.length > 2 ? `${names.slice(0, 2).join(', ')} and ${names.length - 2} more` : names.join(', '));

export function group(rows, keyOf) {
  const groups = new Map();
  for (const row of rows) {
    const key = keyOf(row);
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(row);
  }
  return [...groups.values()];
}

export class Reading {
  #store;
  #range;

  constructor(store, range) {
    this.#store = store;
    this.#range = range;
  }

  get span() {
    return { gte: this.#range.from, lte: this.#range.to };
  }

  has = (type) => Boolean(this.#store.definition(type)) && this.#store.can('read', type);

  /** Every one of them, or a refusal in words: with a part of the list, something that was done would seem never to have happened. `by` is the field with its day. */
  list = async (type, query = {}, by) => (this.has(type) ? (await whole(this.#store, type, query, { by })).map(flat) : []);

  #within = (day) => day >= this.#range.from && day <= this.#range.to;

  /** By a field that holds a business day. */
  days = (type, field, state) => this.list(type, { where: { [field]: this.span }, ...(state && { state }) }, field);

  /** Entries that reached their last state on these days. The moment of it is not a field, so all that ever ended that way are read: `mark` is the reason that each of them has. */
  changed = async (type, state, mark) => (await this.list(type, { state, ...(mark && { where: { [mark]: { ne: '' } } }) })).filter((row) => this.#within(dayOf(row.updatedAt)));

  /** Entries that nobody changes, by the day they were written. */
  written = async (type, where) => (await this.list(type, where && { where })).filter((row) => this.#within(dayOf(row.createdAt)));

  /** Moments are kept in world time, so a day more is asked on both sides. A note is written a day later when a shift runs past midnight. */
  notes = () => this.list('auditNote', { where: { At: { gte: addDays(this.#range.from, -1), lte: addDays(this.#range.to, 2) } } }, 'At');

  async byId(type, ids, known = []) {
    const found = new Map(known.map((row) => [row.id, row]));
    const wanted = this.has(type) ? [...new Set(ids.filter((id) => id && !found.has(id)))] : [];
    for (const entry of await Promise.all(wanted.map((id) => this.#store.get(id)))) if (entry && (entry.type ?? type) === type) found.set(entry.id, flat(entry));
    return found;
  }
}
