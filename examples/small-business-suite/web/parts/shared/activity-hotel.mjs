// What was done at the front desk that costs money, read from the bookings, nights, charges and payments themselves.
import { ZERO, isBlank, orZero, peso, sumOf } from '../hotel/commands/common.mjs';
import { showDate } from '../../shell/dates.mjs';
import { count, group, numbered } from './activity-reading.mjs';

const LAW = { Senior: 'Senior', PWD: 'PWD', Athlete: 'Athlete', SoloParent: 'Solo parent' };
export const isLaw = (kind) => Boolean(LAW[kind]);
export const discountWord = (kind) => LAW[kind] ?? (kind === 'Promo' ? 'Promo' : 'Agreed by hand');
export const hasDiscount = (line) => (line.DiscountKind ?? 'None') !== 'None';
export const takenOff = (lines) => ['LessVat', 'StatutoryDiscount', 'OtherDiscount'].reduce((sum, name) => sum.add(sumOf(lines, name)), ZERO);
export const uniq = (values) => [...new Set(values.filter((value) => !isBlank(value)))];
export const about = (id, ...actions) => (note) => note.SubjectId === id && actions.includes(note.Action);
export const never = () => false;
export const isBelow = (amount) => orZero(amount).cmp(0) < 0;

export const billOf = (booking) => ({ subject: ['Bill', booking?.Number, booking?.GuestName].filter(Boolean).join(' '), place: booking && ['hotel-bill', { id: booking.id }] });
export const saleOf = (sale) => ({
  subject: [{ Layaway: 'Layaway', Return: 'Return' }[sale?.Kind] ?? 'Sale', sale?.Number ?? sale?.Label].filter(Boolean).join(' '), place: sale && [sale.Kind === 'Layaway' ? 'pos-layaway' : 'pos-sale', { id: sale.id }],
});

/** A line that takes back a charge of a finished day carries the reason at the end of its text. */
const reasonOf = (line) => (line.TakesBack ? /, \d{1,2} [A-Z][a-z]{2}\b[^(]*\((.*)\)$/.exec(line.Description)?.[1] ?? '' : line.VoidReason ?? '');
const RULES = ['DiscountKind', 'PercentOff', 'AmountOff', 'DiscountRate'];
const sameDiscount = (a, b) => RULES.every((name) => String(a[name] ?? '') === String(b[name] ?? ''));
const ENDED = { Cancelled: 'Booking cancelled', NoShow: 'No show' };

export async function hotel(read) {
  const [made, voided, given, held] = await Promise.all([
    read.days('folioLine', 'MadeOn'), read.days('folioLine', 'EndedOn', 'Voided'), read.days('roomNight', 'EndedOn', 'Released'), read.days('roomNight', 'MadeOn'),
  ]);
  const closed = held.filter((night) => night.Hold === 'Maintenance');
  const [old, bookings, rooms] = await Promise.all([
    read.byId('folioLine', made.flatMap((line) => [line.Replaces, line.BasedOn, line.TakesBack]), [...made, ...voided]),
    read.byId('booking', [...made, ...voided, ...given].map((row) => row.Booking)), read.byId('room', closed.map((night) => night.Room)),
  ]);
  const gone = goneFrom({ made, voided });
  return [...ended({ given, gone, bookings }), ...chargesOff({ gone, made, bookings, old }), ...discounts({ made, bookings, old }), ...deductions({ made, bookings }), ...closedRooms(closed, rooms)];
}

/** Charges that are no longer on a bill: voided, or taken back by a line of a later day. */
const goneFrom = ({ made, voided }) => [
  ...voided.map((line) => ({ line, of: line.id, date: line.EndedOn, off: line.LineTotal })),
  ...made.filter((line) => line.TakesBack).map((line) => ({ line, of: line.TakesBack, date: line.MadeOn, off: orZero(line.LineTotal).neg() })),
];

function ended({ given, gone, bookings }) {
  return [...bookings.values()].filter((booking) => ENDED[booking.state]).flatMap((booking) => {
    const nights = given.filter((night) => night.Booking === booking.id);
    const last = (booking.History ?? []).findLast((change) => change.state === booking.state);
    if (nights.length === 0 && !last) return [];
    const off = sumOf(gone.filter(({ line }) => line.Booking === booking.id && reasonOf(line) === booking.EndReason), 'off');
    const action = ENDED[booking.state];
    return [{
      id: `ended-${booking.id}`, at: last?.at ?? booking.updatedAt, date: last?.on ?? nights[0].EndedOn, by: booking.by, byName: booking.byName, action, ...billOf(booking),
      detail: [`${showDate(booking.Arrival, 'plain')} to ${showDate(booking.Departure, 'plain')}`, !off.isZero() && `${peso(off)} of charges taken off`].filter(Boolean).join(', '),
      reason: booking.EndReason, isNote: about(booking.id, action),
    }];
  });
}

/** What was taken off a bill on a day for one reason, less what came in its place. A new discount is told by itself. */
function chargesOff({ gone, made, bookings, old }) {
  const isDiscount = ({ line, of }) => made.some((next) => next.Replaces === of && hasDiscount(next) && !sameDiscount(next, old.get(of) ?? line));
  return group(gone.filter((one) => !isDiscount(one)), ({ line, date }) => [line.Booking, reasonOf(line), date].join('|')).flatMap((rows) => {
    const { line, date } = rows[0];
    const [booking, reason, ids] = [bookings.get(line.Booking), reasonOf(line), new Set(rows.map(({ of }) => of))];
    const instead = made.filter((next) => ids.has(next.Replaces));
    const off = sumOf(rows, 'off').sub(sumOf(instead, 'LineTotal'));
    if (!booking || off.cmp(0) <= 0 || (ENDED[booking.state] && reason === booking.EndReason)) return [];
    const isVoid = line.state === 'Voided';
    return [{
      id: `off-${line.id}`, at: isVoid ? line.updatedAt : line.createdAt, date, by: isVoid ? line.by : line.EnteredBy, byName: isVoid ? line.byName : '', action: 'Charge taken off', ...billOf(booking),
      detail: `${numbered(uniq(rows.map((row) => (old.get(row.of) ?? row.line).Description)))}: ${peso(off)} less`, reason,
      approvals: [...rows.flatMap((row) => [row.line.VoidApproval, row.line.Approval]), ...instead.map((next) => next.Approval)],
      isNote: (note) => note.SubjectId === booking.id && Boolean(reason) && [note.Reason, note.Action].includes(reason),
    }];
  });
}

function discounts({ made, bookings, old }) {
  const isKept = (line) => [line.Replaces, line.BasedOn].some((id) => old.has(id) && sameDiscount(line, old.get(id)));
  const isUndone = (line) => line.state === 'Voided' && line.EndedOn === line.MadeOn;
  const fresh = made.filter((line) => hasDiscount(line) && !isBelow(line.Qty) && !isUndone(line) && !isKept(line));
  return group(fresh, (line) => [line.Booking, line.DiscountKind, line.MadeOn].join('|')).map((lines) => {
    const [line] = lines;
    return {
      id: `discount-${line.id}`, at: line.createdAt, date: line.MadeOn, by: line.EnteredBy, action: 'Discount given', ...billOf(bookings.get(line.Booking)), amount: takenOff(lines), detail: discountText(lines),
      approvedBy: line.ApprovedBy, approvals: lines.map((one) => one.Approval), isNote: about(line.Booking, 'Discount given', ...(isLaw(line.DiscountKind) ? [] : ['Discount agreed'])),
    };
  });
}

export function discountText(lines) {
  const names = uniq(lines.map((line) => line.DiscountNames)).join(', ');
  return `${discountWord(lines[0].DiscountKind)}: ${peso(takenOff(lines))} off${names && `, for ${names}`}`;
}

function deductions({ made, bookings }) {
  const fresh = made.filter((line) => line.Kind === 'Deduction' && !line.TakesBack && !line.Replaces && !line.Sale && line.state === 'Posted');
  return group(fresh, (line) => [line.Booking, line.Description, line.MadeOn].join('|')).map((lines) => ({
    id: `deduction-${lines[0].id}`, at: lines[0].createdAt, date: lines[0].MadeOn, by: lines[0].EnteredBy, action: 'Deduction', ...billOf(bookings.get(lines[0].Booking)),
    detail: `${lines[0].Description}: ${peso(sumOf(lines, 'LineTotal'))}`, approvedBy: lines[0].ApprovedBy, approvals: lines.map((line) => line.Approval), isNote: about(lines[0].Booking, 'Deduction', 'Charge moved'),
  }));
}

const closedRooms = (closed, rooms) => group(closed, (night) => [night.Room, night.MadeOn, night.Note].join('|')).map((nights) => ({
  id: `room-${nights[0].id}`, at: nights[0].createdAt, date: nights[0].MadeOn, by: nights.find((night) => night.madeBy)?.madeBy, action: 'Room closed for repair', subject: `Room ${rooms.get(nights[0].Room)?.Code ?? ''}`,
  detail: `${count(nights.length, 'night')} from ${showDate(nights.map((night) => night.Night).sort()[0], 'plain')}`, reason: nights[0].Note, isNote: never,
}));

/** Payments and shifts, of the hotel and the till alike. */
export async function money(read) {
  const [payments, shifts] = await Promise.all([read.days('payment', 'BusinessDate'), read.days('shift', 'BusinessDate', 'Closed')]);
  const wanted = payments.filter((row) => row.state === 'Voided' || ['Refund', 'DepositReturn'].includes(row.Kind));
  const [bookings, sales] = await Promise.all([read.byId('booking', wanted.map((row) => row.Booking)), read.byId('sale', wanted.map((row) => row.Sale))]);
  const of = (row) => (row.Booking ? billOf(bookings.get(row.Booking)) : row.Sale ? saleOf(sales.get(row.Sale)) : { subject: `Payment ${row.Number ?? ''}`.trim() });
  // The row of a sale that was voided says it for its payments.
  const alone = wanted.filter((row) => row.state !== 'Voided' || sales.get(row.Sale)?.state !== 'Voided');
  return [...alone.map((row) => (row.state === 'Voided' ? voidedPayment(row, of(row)) : givenBack(row, of(row)))), ...shifts.flatMap(shiftRows)];
}

const amountOf = (row) => [peso(row.Amount), row.Number && `payment ${row.Number}`].filter(Boolean).join(', ');
const voidedPayment = (row, head) => ({
  id: `payment-${row.id}`, at: row.updatedAt, date: row.BusinessDate, by: row.by, byName: row.byName, action: 'Payment voided', ...head, detail: amountOf(row), reason: row.VoidReason,
  isNote: (note) => note.Action === 'Payment voided' && (row.Number ? String(note.Detail ?? '').endsWith(row.Number) : [row.Booking, row.Customer].includes(note.SubjectId)),
});
const givenBack = (row, head) => ({
  id: `payment-${row.id}`, at: row.PaidAt, date: row.BusinessDate, by: row.EnteredBy, action: row.Kind === 'Refund' ? 'Refund' : 'Deposit given back', ...head, detail: amountOf(row), reason: row.Note,
  approvedBy: row.ApprovedBy, approvals: [row.Approval], isNote: (note) => Boolean(row.Approval && note.Approval === row.Approval) || (Boolean(row.Sale) && about(row.Sale, 'Goods taken back', 'Layaway cancelled')(note)),
});

function shiftRows(shift) {
  const off = orZero(shift.OverShort);
  if (off.isZero()) return [];
  return [{
    id: `short-${shift.id}`, at: shift.ClosedAt, date: shift.BusinessDate, by: shift.ClosedBy ?? shift.by, action: 'Shift closed over or short', subject: `Shift ${shift.Number ?? ''}`.trim(), detail: `${peso(off.abs())} ${isBelow(off) ? 'short' : 'over'}`,
    reason: shift.CloseNote, isNote: about(shift.id, 'Shift closed over or short', 'Shift closed with a difference'),
  }];
}
