// A look at many days at once. What the parts ask for one day after another is read for the whole range in one go, and nothing is asked twice.
// It is for reading only, and for one look: it never sees what is saved after it was made.
import { conditionsOf, meets } from '../../engine/filters.mjs';
import { withTotals } from '../../engine/local-store.mjs';
import { lower, same } from '../../engine/package.mjs';

const DAY_AT_END = /:([0-9]{4}-[0-9]{2}-[0-9]{2})$/;

export class RangeView {
  #kept = new Map();

  constructor(store, { from, to }) {
    Object.assign(this, { store, from, to });
  }

  definition(type) {
    return this.store.definition(type);
  }

  can(...asked) {
    return this.store.can(...asked);
  }

  get(id) {
    return this.#once(`get ${id}`, () => this.store.get(id));
  }

  async list(type, query = {}) {
    const where = query.where ?? {};
    if (this.#isInside(type, where)) {
      // Too many for one look: then the days are asked for one by one.
      const tooMany = (error) => { if (!error.cutOff) throw error; return null; };
      const all = await this.#once(`range ${type}`, () => this.store.list(type, { where: { BusinessDate: { gte: this.from, lte: this.to } } }).catch(tooMany));
      if (all) return this.#pick(all, type, where, query.state);
    }
    return this.#once(JSON.stringify([type, query]), () => this.store.list(type, query));
  }

  /** An entry of the journal that a part posts for a day has the day at the end of its source, and is dated on that day. */
  #isInside(type, { BusinessDate, SourceId, ...others }) {
    const day = BusinessDate ?? (type === 'journal' && Object.keys(others).length === 0 ? DAY_AT_END.exec(SourceId)?.[1] : null);
    return typeof day === 'string' && day >= this.from && day <= this.to;
  }

  #pick(all, type, where, state) {
    const byName = new Map(this.store.definition(type).fields.map((field) => [lower(field.name), field]));
    const wanted = conditionsOf({ name: type, byName }, where);
    const found = all.filter((entry) => (state === undefined || same(entry.state, state)) && meets(entry.data, wanted));
    return withTotals(found, found.length);
  }

  #once(key, read) {
    if (!this.#kept.has(key)) this.#kept.set(key, read());
    return this.#kept.get(key);
  }
}
