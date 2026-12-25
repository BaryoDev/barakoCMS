// The activity log, and several shifts side by side.
import { isReceivedOnAccount, markCollected } from '../../shared/collected.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { cmp, dayOf, dec, fail, getOne, isBlank, listAll, stored, sumOf } from '../commands/common.mjs';
import { countedOf, differencesOf } from './shift.mjs';
import { aroundDays, byId, rangeOf } from './reading.mjs';

/** Newest first: { from, to, staff, action, search }. `actions` are the kinds found in these days, for a filter. */
export async function activityLog(store, options) {
  const range = rangeOf(options);
  const { staff, action, search } = options;
  const [notes, people] = await Promise.all([listAll(store, 'auditNote', { where: { At: aroundDays(range), ...(staff && { Staff: staff }) } }), listAll(store, 'staff')]);
  const named = new Map(people.map((p) => [p.id, p.Name]));
  const inDays = notes.filter((n) => dayOf(n.At) >= range.from && dayOf(n.At) <= range.to).sort((a, b) => cmp(b.At, a.At));
  const words = String(search ?? '').trim().toLowerCase();
  const rows = inDays.filter((n) => !action || n.Action === action).map((n) => ({
    id: n.id, at: n.At, date: dayOf(n.At), staff: n.Staff ?? null, name: named.get(n.Staff) ?? '', action: n.Action, subject: n.Subject ?? '', subjectId: n.SubjectId ?? null, 
    detail: [n.Detail, n.Reason && `Reason: ${n.Reason}`].filter(Boolean).join('. '), reason: n.Reason ?? '', approvedBy: named.get(n.ApprovedBy) ?? '',
  })).filter((row) => !words || [row.subject, row.detail, row.name, row.action].some((text) => text.toLowerCase().includes(words)));
  return { ...range, rows, actions: [...new Set(inDays.map((n) => n.Action))].sort() };
}

const MEANS = { cash: 'Cash', card: 'Card', cheque: 'Cheque', eWallet: 'EWallet', bank: 'BankTransfer', onCredit: 'OnCredit' };
// Opening, expected and counted cash have no sum: what one shift hands to the next would be in it twice.
const SUMS = [...Object.keys(MEANS), 'takenOutCash', 'overShort', 'deposits', 'refunds', 'onAccount'];

/** Only the shifts chosen: { shifts: [ids] }. Each row is what the report of that shift says, and the totals are their sums. For the cash of a whole day see dayReport. */
export async function multiShiftSummary(store, { shifts: ids }) {
  if (!Array.isArray(ids) || ids.length === 0) fail('Choose at least one shift.', 'shifts');
  const shifts = await Promise.all([...new Set(ids)].map((id) => getOne(store, 'shift', id, 'Choose the shifts again.', 'shifts')));
  shifts.sort((a, b) => cmp(a.OpenedAt, b.OpenedAt));
  const [figures, cashiers] = await Promise.all([Promise.all(shifts.map((shift) => drawerFigures(store, shift))), byId(store, shifts.map((s) => s.Cashier))]);
  const collected = await Promise.all(figures.map(({ payments }) => markCollected(store, payments)));
  const rows = shifts.map((shift, i) => {
    const { byMeans, deposits, refunds, openingCash, takenOutCash, expectedCash } = figures[i];
    const counted = shift.state === 'Closed' && !isBlank(shift.CountedCash) ? shift.CountedCash : null;
    const differences = differencesOf(countedOf(shift), figures[i].expected);
    return {
      id: shift.id, number: shift.Number, date: shift.BusinessDate, drawer: shift.Drawer, cashier: cashiers.get(shift.Cashier)?.Name ?? '', state: shift.state, openedAt: shift.OpenedAt, closedAt: shift.ClosedAt ?? null,
      ...Object.fromEntries(Object.entries(MEANS).map(([name, means]) => [name, byMeans.find((m) => m.means === means)?.net ?? 0])), openingCash, takenOutCash, expectedCash,
      countedCash: counted, overShort: counted === null ? null : stored(dec(counted).sub(expectedCash)), differences, expected: figures[i].expected, counted: countedOf(shift), deposits: deposits.taken, refunds, onAccount: stored(sumOf(collected[i].filter(isReceivedOnAccount), 'Amount')),
    };
  });
  return { rows, totals: Object.fromEntries(SUMS.map((name) => [name, stored(sumOf(rows, name))])) };
}
