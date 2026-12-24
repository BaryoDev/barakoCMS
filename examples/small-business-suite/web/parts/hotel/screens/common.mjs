import { html, useEffect, useList, useLoad, StatusTag, Notice, Button, dec, showDate, daysBetween } from '../../../shell/kit.mjs';

export const DESK = ['Front desk', 'Supervisor'];
export const MANAGERS = ['Supervisor'];
export const REPORT_READERS = ['Supervisor', 'Bookkeeper'];
export const EVERYONE = ['Front desk', 'Supervisor', 'Housekeeping', 'Bookkeeper'];

export const BOOKING_STATUS = {
  Reserved: { label: 'Reserved', tone: 'info' },
  InHouse: { label: 'In house', tone: 'good' },
  CheckedOut: { label: 'Checked out', tone: 'neutral' },
  Cancelled: { label: 'Cancelled', tone: 'neutral' },
  NoShow: { label: 'No show', tone: 'wait' },
};
export const ROOM_STATE = {
  Clean: { label: 'Clean', tone: 'good' },
  Inspected: { label: 'Checked, ready', tone: 'good' },
  Dirty: { label: 'To clean', tone: 'wait' },
  Cleaning: { label: 'Being cleaned', tone: 'info' },
  OutOfOrder: { label: 'Out of order', tone: 'bad' },
};
export const SOURCES = [
  { value: 'WalkIn', label: 'Walk in' }, { value: 'Phone', label: 'Phone' }, { value: 'Online', label: 'Online' },
  { value: 'Agent', label: 'Agent' }, { value: 'Other', label: 'Other' },
];
export const CHARGE_KINDS = {
  Room: 'Room', ExtraBed: 'Extra bed', ExtraBreakfast: 'Extra breakfast', LateCheckOut: 'Late check-out', Item: 'Item or service',
  Function: 'Function room', Package: 'Package', Restaurant: 'Restaurant', Other: 'Other', Deduction: 'Deduction',
};
export const DISCOUNT_KINDS = { None: 'None', Senior: 'Senior', PWD: 'PWD', Athlete: 'Athlete', SoloParent: 'Solo parent', Promo: 'Promo', Manual: 'Other discount' };
export const PAYMENT_KINDS = { Payment: 'Payment', Deposit: 'Deposit', DepositUse: 'Deposit used', DepositReturn: 'Deposit returned', Refund: 'Refund', OnAccount: 'Charged to account' };
export const GIVEN_BACK = ['DepositReturn', 'Refund'];
export const METHOD_KINDS = {
  Cash: 'Cash', Card: 'Card', Cheque: 'Cheque', EWallet: 'E-wallet', BankTransfer: 'Bank transfer', OnCredit: 'On credit', FromDeposit: 'From the deposit',
};
export const paidBy = (p) => (p.methodName && p.methodName !== p.MethodKind ? p.methodName : METHOD_KINDS[p.MethodKind] ?? p.MethodKind);

const tag = (map, value) => {
  const { label, tone } = map[value] ?? { label: value || '-', tone: 'neutral' };
  return html`<${StatusTag} tone=${tone}>${label}<//>`;
};
export const BookingTag = ({ state }) => tag(BOOKING_STATUS, state);
export const RoomTag = ({ state }) => tag(ROOM_STATE, state);

export const plural = (count, one, many = `${one}s`) => `${count} ${count === 1 ? one : many}`;
export const nightsText = (from, to) => plural(daysBetween(from, to), 'night');
export const stayText = (from, to) => (from === to ? `${showDate(from, 'short')}, left the same day` : `${showDate(from, 'short')} to ${showDate(to, 'short')}, ${nightsText(from, to)}`);
export const above = (x) => dec(x || 0).cmp(0) > 0;
export const below = (x) => dec(x || 0).cmp(0) < 0;
export const isManager = (ctx) => ['owner', 'admin', 'supervisor'].includes(String(ctx.user.role ?? '').toLowerCase());
export const guestName = (c) => (c ? [c.FirstName, c.LastName].filter(Boolean).join(' ') || c.Company || '' : '');
export const options = (map) => Object.entries(map).map(([value, label]) => ({ value, label }));

/** A stored entry with its fields at the top. A field called State or Id never collides with these two small names. */
export const flat = (entry) => ({ ...entry.data, id: entry.id, state: entry.state });

export function useRows(store, type, query) {
  const list = useList(store, type, query);
  return { ...list, rows: list.rows.map(flat) };
}

const bySort = (a, b) => (a.Sort ?? 9999) - (b.Sort ?? 9999) || String(a.Code ?? a.Name).localeCompare(String(b.Code ?? b.Name), 'en', { numeric: true });
export const inUse = (rows) => rows.filter((r) => !r.Inactive);

/** The lists the desk chooses from, read together so that no box fills in after another. */
export function useLists(store, types) {
  return useLoad(async () => {
    const found = await Promise.all(types.map((type) => store.list(type)));
    return Object.fromEntries(types.map((type, i) => [type, found[i].map(flat).sort(bySort)]));
  }, [store, types.join()]);
}

/** Finds the shift this person is working in and tells every screen. */
export function useShift(store, ctx) {
  const { rows, loading, error, reload } = useRows(store, 'shift', { state: 'Open' });
  const shift = rows.find((s) => s.id === ctx.shift) ?? rows[0] ?? null;
  useEffect(() => {
    if (loading || error) return;
    if ((shift?.id ?? null) === (ctx.shift ?? null)) return;
    ctx.update({ shift: shift?.id ?? null, businessDate: shift?.BusinessDate ?? null });
  }, [loading, error, shift?.id, ctx.shift]);
  return { shift, open: rows, loading, error, reload };
}

export const NoShift = ({ navigate, children = 'Money can be taken only while a shift is open.' }) => html`<${Notice} tone="wait" title="No shift is open"
  action=${html`<${Button} onClick=${() => navigate('hotel-shift')}>Open a shift<//>`}>${children}<//>`;

/** What is said after a save, with anything the command wants the clerk to know. */
export const said = (title, detail = '', more = {}) => (r) => ({ title, detail: [detail, ...(r?.result?.warnings ?? [])].filter(Boolean).join(' '), ...more });
