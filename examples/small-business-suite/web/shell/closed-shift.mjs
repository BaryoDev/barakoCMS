import { addDays, showDate, showTime } from './dates.mjs';

// The words of the package's own rules, and of a shift that was opened here, refused, and taken out.
const SHIFT_IS_GONE = /shift is closed|'Shift' references/i;

/** The shift a refused entry belongs to, when that shift can take no more entries, or null. */
export function closedShiftOf(item) {
  if (item.status !== 'conflict' || !SHIFT_IS_GONE.test(item.message ?? '')) return null;
  return item.steps.find((step) => step.data?.Shift)?.data.Shift ?? null;
}

export const businessDayOf = (steps) => steps.find((step) => step.data?.BusinessDate)?.data.BusinessDate ?? null;

/** What can be done with entries of a day. Whatever is sold or paid has the day of its shift, and a shift can be opened for today or yesterday. */
export function placesFor(day, shifts, today) {
  const ofThatDay = shifts.filter((shift) => shift.day === day);
  if (ofThatDay.length > 0) return ofThatDay.map(({ id, label }) => ({ value: id, label }));
  const mayOpen = day >= addDays(today, -1);
  return [
    ...(mayOpen ? [{ value: 'new', label: `A new shift for ${showDate(day)}, for these entries only` }] : []),
    ...shifts.map((shift) => ({ value: shift.id, label: `${shift.label}. They get the date ${showDate(shift.day)}, and the note says ${showDate(day)}`, day: shift.day })),
  ];
}

/** A shift for entries that come late. Its drawer starts empty: what was taken was counted, or not, in the shift that is closed. */
export async function openLateShift(store, { from, day, now = new Date() }) {
  const [closed, staff] = await Promise.all([store.get(from).catch(() => null), store.list('staff')]);
  const me = staff.find((person) => person.data.UserId === store.user.id);
  if (!me) throw new Error('Your sign-in is not linked to a name in the staff list, so you cannot open a shift. Ask a supervisor.');
  const id = crypto.randomUUID();
  await store.batch([{ op: 'create', contentType: 'shift', id, data: { Key: id, Cashier: me.id, Drawer: `${closed?.data.Drawer ?? 'Drawer'}, late entries of ${day}`, BusinessDate: day, OpenedAt: now.toISOString(), OpeningCash: 0 } }], { key: id });
  return id;
}

/** The same entries in another shift, with a note of what happened. day is given when that shift is of another day. */
function inShift(steps, { from, to, day, note, takesNote }) {
  const own = businessDayOf(steps);
  return steps.map((given) => {
    const step = day && given.data?.BusinessDate === own ? { ...given, data: { ...given.data, BusinessDate: day } } : given;
    if (step.data?.Shift !== from) return step;
    const data = { ...step.data, Shift: to };
    if (step.op === 'create' && takesNote(step.contentType)) data.Note = [data.Note, note].filter(Boolean).join(' ');
    return { ...step, data };
  });
}

/**
 * Enters everything on this device that was meant for a closed shift into an open one. What builds on an entry is
 * refused only after that entry has gone through, so it looks again until nothing is left. Answers how many there were.
 */
export async function moveToShift(store, { from, to, day, reason }) {
  const takesNote = (type) => store.definition(type)?.fields.some((field) => field.name === 'Note') ?? false;
  // What another person left waiting is sent only by them, so it is not refused yet, but it will be.
  const wouldBeRefused = (item) => item.status === 'waiting' && item.user.id !== store.user.id && item.steps.some((step) => step.data?.Shift === from);
  const next = () => store.queue().find((item) => closedShiftOf(item) === from || wouldBeRefused(item));
  let count = 0;
  for (let item = next(); item; item = next()) {
    const own = businessDayOf(item.steps);
    const moved = day && day !== own ? `It belongs to ${showDate(own)}. ` : '';
    const note = `Entered by ${item.user.name} on ${showTime(item.at)} without internet. That shift was closed before it was sent. ${moved}${reason}`.trim();
    await store.revise(item.key, (steps) => inShift(steps, { from, to, day, note, takesNote }));
    count++;
  }
  return count;
}
