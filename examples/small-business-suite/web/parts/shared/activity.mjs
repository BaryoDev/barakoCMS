// The activity report of the whole business: the notes that were written, and what the entries themselves show where there is no note.
import { addDays, cmp, dayOf, orZero, peso } from '../hotel/commands/common.mjs';
import { rangeOf } from '../hotel/reports/reading.mjs';
import { Reading } from './activity-reading.mjs';
import { billOf, saleOf } from './activity-hotel.mjs';
import { SOURCES } from './activity-sources.mjs';
import { askedBy } from './approval.mjs';

const APPROVED = {
  Bill: 'money off a bill', Refund: 'a refund', DepositReturn: 'a deposit given back', CheckOut: 'leaving with an amount open', CreditLimit: 'charging to account', Credit: 'a sale on account', Discount: 'a lower price at the till',
  Return: 'goods taken back', Cancel: 'giving up a sale', LateShift: 'a shift of another day', ProjectCost: 'a large project cost', StockValue: 'an unusual cost of goods', Voucher: 'a large payment',
};

// What an earlier edition called it, and what it is called now.
const RENAMED = { 'Shift closed with a difference': 'Shift closed over or short' };

/** The same day, or the next one for work after midnight. */
const isOn = (date, at) => [date, addDays(date, 1)].includes(dayOf(at));

/** Newest first: { from, to, staff, action, search }. `actions` are the kinds found on these days, for a filter. */
export async function activity(store, options) {
  const range = rangeOf(options);
  const inside = (row) => row.date >= range.from && row.date <= range.to;
  const reading = new Reading(store, range);
  const [notes, people, approvals, ...found] = await Promise.all([
    reading.notes(), reading.list('staff'), reading.days('approval', 'BusinessDate'), ...SOURCES.filter(({ needs }) => reading.has(needs)).map(({ read }) => read(reading)),
  ]);
  const seen = found.flat();
  const heads = await headsOf(reading, notes.map((note) => note.SubjectId));
  const agreed = await reading.byId('approval', notes.map((note) => note.Approval), approvals);
  const said = notes.map((note) => ({
    id: note.id, at: note.At, date: dayOf(note.At), staff: askedBy(note, agreed.get(note.Approval)), action: RENAMED[note.Action] ?? note.Action, subject: note.Subject, detail: withAmount(note, seen), reason: note.Reason, approvedBy: note.ApprovedBy, ...headOf(reading, note, heads),
  }));
  const alone = seen.filter((row) => !notes.some((note) => row.isNote(note) && isOn(row.date, note.At)));
  const told = await onlyApproved(reading, { approvals, notes, seen });
  const names = new Map(people.map((p) => [p.id, p.Name]));
  const bySignIn = new Map(people.filter((p) => p.UserId).map((p) => [p.UserId, p.id]));
  const all = [...said, ...alone, ...told].filter(inside).map((row) => finished(row, names, bySignIn)).sort((a, b) => cmp(b.order, a.order));
  const words = String(options.search ?? '').trim().toLowerCase();
  const rows = all.filter((row) => (!options.staff || row.staff === options.staff) && (!options.action || row.action === options.action))
    .filter((row) => !words || [row.subject, row.detail, row.name, row.action].some((text) => text.toLowerCase().includes(words)));
  return { ...range, rows, actions: [...new Set(all.map((row) => row.action))].sort() };
}

const hasAmount = (text) => /\d\.\d\d(?!\d|%)/.test(text);

/** A note that says "10% off" or only the goods is told with the amount that its entry has. */
function withAmount(note, seen) {
  const detail = note.Detail ?? '';
  const amount = hasAmount(detail) ? null : seen.find((row) => row.amount && row.isNote(note) && isOn(row.date, note.At))?.amount;
  return amount ? [detail.replace(/\.$/, ''), peso(amount)].filter(Boolean).join(', ') : detail;
}

/** An approval that nothing else in the list names: for something that is not listed by itself, or agreed to and never used. */
async function onlyApproved(reading, { approvals, notes, seen }) {
  const used = new Set([...notes.map((note) => note.Approval), ...seen.flatMap((row) => row.approvals ?? [])]);
  const isSaid = (one) => notes.some((note) => note.SubjectId === one.Subject && [note.Reason, note.Action].includes(one.Reason) && isOn(one.BusinessDate, note.At));
  const left = approvals.filter((one) => !used.has(one.id) && !isSaid(one));
  const heads = await headsOf(reading, left.map((one) => one.Subject));
  return left.map((one) => ({
    id: `approval-${one.id}`, at: one.createdAt, date: one.BusinessDate, staff: one.RequestedBy, action: 'Approval given', ...(heads.get(one.Subject) ?? { subject: one.Action === 'Voucher' ? one.Subject : '' }),
    detail: [`For ${APPROVED[one.Action] ?? one.Action}`, !orZero(one.Amount).isZero() && `up to ${peso(one.Amount)}`].filter(Boolean).join(', '), reason: one.Reason, approvedBy: one.ApprovedBy,
  }));
}

const isId = (text) => /^[0-9a-f]{8}-[0-9a-f-]{27}$/i.test(text ?? '');

/** The bills and sales among these ids, as they are called now. A note written with a new booking could not know its number yet. */
async function headsOf(reading, ids) {
  const known = ids.filter(isId);
  const [bookings, sales] = await Promise.all([reading.byId('booking', known), reading.byId('sale', known)]);
  return new Map([...[...bookings.values()].map((row) => [row.id, billOf(row)]), ...[...sales.values()].map((row) => [row.id, saleOf(row)])]);
}

function headOf(reading, { Subject, SubjectId }, heads) {
  if (heads.has(SubjectId)) return heads.get(SubjectId);
  return SubjectId && String(Subject).startsWith('Shift ') && reading.has('booking') ? { place: ['hotel-shift', { id: SubjectId }] } : {};
}

/** An entry that came in much later, or was copied in, has the day it was for and no time. */
function finished({ id, at, date, staff, by, byName, action, subject, detail, reason, approvedBy, place }, names, bySignIn) {
  const time = at && isOn(date, at) ? new Date(at).toISOString() : null;
  const person = staff ?? bySignIn.get(by) ?? null;
  return {
    id, at: time, date, order: time ?? `${date}T00`, staff: person, name: names.get(person) ?? byName ?? '', action, subject: subject ?? '', place: place ?? null,
    detail: [detail, reason && `Reason: ${reason}`].filter(Boolean).join('. '), approvedBy: names.get(approvedBy) ?? '',
  };
}
