// How long an amount has been due. Receivables and payables are aged the same way.
import { ZERO, daysBetween, stored } from './commands/common.mjs';

export const AGES = ['notDue', 'days30', 'days60', 'days90', 'over90'];
export const ageOf = (dueDate, date) => {
  const late = dueDate ? daysBetween(dueDate, date) : 0;
  if (late <= 0) return 'notDue';
  if (late <= 30) return 'days30';
  if (late <= 60) return 'days60';
  return late <= 90 ? 'days90' : 'over90';
};

/** rows: [{ age, amount }] gives { notDue, days30, days60, days90, over90, total }. */
export function agesOf(rows) {
  const sums = Object.fromEntries(AGES.map((age) => [age, ZERO]));
  let total = ZERO;
  for (const { age, amount } of rows) {
    sums[age] = sums[age].add(amount);
    total = total.add(amount);
  }
  return { ...Object.fromEntries(AGES.map((age) => [age, stored(sums[age])])), total: stored(total) };
}
