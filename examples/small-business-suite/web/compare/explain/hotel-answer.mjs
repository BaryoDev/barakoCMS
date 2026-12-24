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

/** The fields where the two differ, or where the suite has no figure. */
export const differing = ({ earlier, suite }) => Object.keys(suite).filter((field) => isMissing(suite[field]) || !same(earlier[field], suite[field]));

/**
 * `suite` is only copied here, never filled in from `earlier`. A field the suite gives no figure for becomes null.
 * `why` is { field: reasonId }, and `why.all` stands for every field it does not name. A field without either is left unexplained, not given a guess.
 */
export function compared(earlier, suite, why) {
  const answer = { earlier, suite: Object.fromEntries([...new Set([...Object.keys(earlier), ...Object.keys(suite)])].map((field) => [field, suite[field] ?? null])) };
  const reasons = differing(answer).map((field) => [field, why[field] ?? why.all]).filter(([, id]) => id);
  return { ...answer, reasons: Object.fromEntries(reasons) };
}
