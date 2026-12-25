// How the activity report reads the store: each kind of entry for some days, and the ones they name once.
import { addDays, dayOf } from '../hotel/commands/common.mjs';

export const LOG_LIMIT = 20000;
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
  capped = false;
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

  async list(type, query = {}) {
    if (!this.has(type)) return [];
    const rows = await this.#store.list(type, { limit: LOG_LIMIT, ...query });
    this.capped ||= Boolean(rows.capped);
    return rows.map(flat);
  }

  #within = (day) => day >= this.#range.from && day <= this.#range.to;

  /** By a field that holds a business day. */
  days = (type, field, state) => this.list(type, { where: { [field]: this.span }, ...(state && { state }) });

  /** Entries that reached their last state on these days. Only for a kind that seldom ends that way, because all of them are read. */
  changed = async (type, state) => (await this.list(type, { state })).filter((row) => this.#within(dayOf(row.updatedAt)));

  /** Entries that nobody changes, by the day they were written. */
  written = async (type, where) => (await this.list(type, where && { where })).filter((row) => this.#within(dayOf(row.createdAt)));

  /** Moments are kept in world time, so a day more is asked on both sides. A note is written a day later when a shift runs past midnight. */
  notes = () => this.list('auditNote', { where: { At: { gte: addDays(this.#range.from, -1), lte: addDays(this.#range.to, 2) } } });

  async byId(type, ids, known = []) {
    const found = new Map(known.map((row) => [row.id, row]));
    const wanted = this.has(type) ? [...new Set(ids.filter((id) => id && !found.has(id)))] : [];
    for (const entry of await Promise.all(wanted.map((id) => this.#store.get(id)))) if (entry && (entry.type ?? type) === type) found.set(entry.id, flat(entry));
    return found;
  }
}
