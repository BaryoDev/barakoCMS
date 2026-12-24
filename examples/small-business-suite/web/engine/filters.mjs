// What `where` in list() may ask, the same in every store:
//   { Booking: id }                                 the field holds exactly this
//   { Night: { gte: '2026-03-01', lte: '2026-03-14' } }   every condition must hold: eq, ne, lt, lte, gt, gte, contains, has
// An entry without a value in the field matches none of the conditions in braces, `ne` included, as on the server.
// Dates are ordered as text, which is right for the way they are written. Other text has no order here, because databases order it differently.

import { asJson, lower, same, StoreError } from './package.mjs';
import { deepEqual } from './validate.mjs';

const ORDERED = { lt: (n) => n < 0, lte: (n) => n <= 0, gt: (n) => n > 0, gte: (n) => n >= 0 };
const OPERATORS = new Set(['eq', 'ne', 'contains', 'has', ...Object.keys(ORDERED)]);
const DATE_LIKE = /^\d{4}(-|$)[\d:.TZ+-]*$/;

/** The conditions of a where as a list of { name, op, value }. A plain value has the op `is`. */
export function conditionsOf(type, where) {
  return Object.entries(where).flatMap(([asked, value]) => {
    const name = type.byName.get(lower(asked))?.name;
    if (!name) throw new StoreError(400, `'${type.name}' does not declare '${asked}'.`);
    if (value === null || typeof value !== 'object' || Array.isArray(value)) return [{ name, op: 'is', value: value === undefined ? null : value }];
    const given = Object.entries(asJson(value));
    if (given.length === 0) throw new StoreError(400, `The filter on '${name}' is empty.`);
    for (const [op, wanted] of given) check(name, op, wanted);
    return given.map(([op, wanted]) => ({ name, op, value: wanted }));
  });
}

function check(name, op, value) {
  if (!OPERATORS.has(op)) throw new StoreError(400, `Unknown operator '${op}' on '${name}'.`);
  if (value === null || typeof value === 'object') throw new StoreError(400, `The filter on '${name}' needs a value.`);
  if (ORDERED[op] && typeof value !== 'number' && !DATE_LIKE.test(value)) throw new StoreError(400, `'${name}' can only be compared with a number or a date.`);
}

export const meets = (data, conditions) => conditions.every((condition) => holds(data[condition.name] ?? null, condition));

function holds(held, { op, value }) {
  if (op === 'is') return deepEqual(held, value);
  if (held === null) return false;
  if (op === 'has') return Array.isArray(held) && held.some((one) => same(one, value));
  if (op === 'contains') return typeof held !== 'object' && String(held).toLowerCase().includes(String(value).toLowerCase());
  if (op === 'eq' || op === 'ne') return deepEqual(held, value) === (op === 'eq');
  return typeof held === typeof value && ORDERED[op](held < value ? -1 : held > value ? 1 : 0);
}
