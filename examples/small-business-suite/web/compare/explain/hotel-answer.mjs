// The shape of an answer: figures as text, and a reason for every field where the two methods differ.
import { dec } from '../../engine/decimal.mjs';

export const money = (value) => dec(value).toFixed(2);
export const count = (value) => String(value);

/** Dates and times in the facts are local text, "2021-05-18 13:20", so the day is what stands there. */
export const dateOf = (text) => String(text).slice(0, 10);
export const timeOf = (text) => String(text).slice(11, 16) || '12:00';

const isMissing = (value) => value === null || value === undefined;
/** Rows can come in any order. A plain list keeps the order of the facts. */
const isRows = (value) => Array.isArray(value) && value.some((row) => row !== null && typeof row === 'object');
const plain = (value) => JSON.stringify(isRows(value) ? value.map((row) => JSON.stringify(Object.entries(row).sort())).sort() : value);
const same = (a, b) => plain(a) === plain(b);

/**
 * `suite` is only copied here, never filled in from `earlier`. A field the suite gives no figure for becomes null.
 * `why` is { field: reasonId }, and `why.all` stands for every field it does not name.
 */
export function compared(earlier, suite, why) {
  const answer = Object.fromEntries([...new Set([...Object.keys(earlier), ...Object.keys(suite)])].map((field) => [field, suite[field] ?? null]));
  const differing = Object.keys(answer).filter((field) => isMissing(answer[field]) || !same(earlier[field], answer[field]));
  return { earlier, suite: answer, reasons: Object.fromEntries(differing.map((field) => [field, why[field] ?? why.all ?? 'perCharge'])) };
}
