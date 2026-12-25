// Which open shift of a person their money goes into, and which shifts were entered after their day.
import { dayOf, showDate, showTime } from '../../shell/dates.mjs';

/**
 * A shift only for entries that came late: opened on a later day than its own, or sent so late that somebody had to approve it. The night shift is
 * not one: it was opened on its own day and is still open after midnight.
 */
export const isLateShift = ({ Approval, OpenedAt, BusinessDate }) => Boolean(Approval) || dayOf(OpenedAt) > BusinessDate;

/** The shift that `me`, an id of staff, works in now, or null, and their late ones that are still open. Money never goes into a late one by itself. */
export function ownShifts(open, me) {
  const mine = me ? open.filter((shift) => shift.Cashier === me).sort((a, b) => (a.BusinessDate < b.BusinessDate ? 1 : -1)) : [];
  return { own: mine.find((shift) => !isLateShift(shift)) ?? null, late: mine.filter(isLateShift) };
}

/** What the owner reads on a shift that was entered after its day, by the clock of the server where it is known, or ''. */
export function lateWords(shift) {
  const at = shift.createdAt ?? shift.OpenedAt;
  if (!isLateShift(shift) && dayOf(at) <= shift.BusinessDate) return '';
  return `Late: for ${showDate(shift.BusinessDate)}, entered ${showTime(at)}${shift.Approval ? ', approved' : ''}`;
}
