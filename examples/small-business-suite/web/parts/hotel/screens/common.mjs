import { html, useList, useLoad, StatusTag, dec, sum, showDate, daysBetween, today } from '../../../shell/kit.mjs';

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
/** Out of order waits for a repair, not for a cleaner. */
export const isOut = (room) => room.state === 'OutOfOrder';
/** Work for housekeeping: a room that is not ready, or one whose guest slept there and stays on. */
export const needsWork = (room) => !['Clean', 'Inspected', 'OutOfOrder'].includes(room.state) || Boolean(room.stayClean);
export const SOURCES = [
  { value: 'WalkIn', label: 'Walk in' }, { value: 'Phone', label: 'Phone' }, { value: 'Online', label: 'Online' },
  { value: 'Agent', label: 'Agent' }, { value: 'Other', label: 'Other' },
];
export const CHARGE_KINDS = {
  Room: 'Room', ExtraBed: 'Extra bed', ExtraBreakfast: 'Extra breakfast', LateCheckOut: 'Late check-out', Item: 'Item or service',
  Function: 'Function room', Package: 'Package', Restaurant: 'Restaurant', Other: 'Other', Deduction: 'Deduction',
};
export const DISCOUNT_KINDS = { None: 'None', Senior: 'Senior', PWD: 'PWD', Athlete: 'Athlete', SoloParent: 'Solo parent', Promo: 'Promo', Manual: 'Other discount' };
export const PAYMENT_KINDS = { Payment: 'Payment', Deposit: 'Deposit', DepositUse: 'Deposit used', DepositReturn: 'Deposit returned', Refund: 'Refund', OnAccount: 'Received on account' };
export const GIVEN_BACK = ['DepositReturn', 'Refund'];
export const METHOD_KINDS = {
  Cash: 'Cash', Card: 'Card', Cheque: 'Cheque', EWallet: 'E-wallet', BankTransfer: 'Bank transfer', OnCredit: 'On credit', FromDeposit: 'From the deposit', ToRoom: 'To a room',
};
const ON_CREDIT = { Payment: 'Charged to account', OnAccount: 'Charged to account', Refund: 'Taken off the account' };
/** No money changes hands when a bill goes on account. It comes in later, and is then received on account. The till marks such a payment with isCollected. */
export const paymentName = (p) => (p.MethodKind === 'OnCredit' && ON_CREDIT[p.Kind]) || (p.isCollected && PAYMENT_KINDS.OnAccount) || PAYMENT_KINDS[p.Kind] || p.Kind;
export const paidBy = (p) => (p.methodName && p.methodName !== p.MethodKind ? p.methodName : METHOD_KINDS[p.MethodKind] ?? p.MethodKind);

const tag = (map, value) => {
  const { label, tone } = map[value] ?? { label: value || '-', tone: 'neutral' };
  return html`<${StatusTag} tone=${tone}>${label}<//>`;
};
export const BookingTag = ({ state }) => tag(BOOKING_STATUS, state);
export const RoomTag = ({ state }) => tag(ROOM_STATE, state);

export const plural = (count, one, many = `${one}s`) => `${count} ${count === 1 ? one : many}`;
export const nightsText = (from, to) => plural(daysBetween(from, to), 'night');
/** What the payments of a bill put on the guest's account, and what came in for it since. Nothing of this is money in the drawer on the day of the bill. */
export function accountOf(payments) {
  const all = (test) => sum(payments.filter(test).map((p) => p.Amount));
  const owed = (kind) => all((p) => p.Kind === kind && p.MethodKind === 'OnCredit');
  return { charged: owed('Payment').sub(owed('Refund')), received: all((p) => p.Kind === 'OnAccount') };
}

const yearOf = (day) => String(day).slice(0, 4);
/** The year is said only when it is not this one. */
export const dayText = (day) => showDate(day, yearOf(day) === yearOf(today()) ? 'short' : 'plain');
export const daysText = (from, to) => (yearOf(from) === yearOf(to) ? `${showDate(from, 'short')} to ${dayText(to)}` : `${showDate(from, 'plain')} to ${showDate(to, 'plain')}`);
export const stayText = (from, to) => (from === to ? `${dayText(from)}, left the same day` : `${daysText(from, to)}, ${nightsText(from, to)}`);
/** On paper, which is kept for years. */
export const paperStay = (from, to) => (from === to ? `${showDate(from, 'plain')}, left the same day` : `${showDate(from, 'plain')} to ${showDate(to, 'plain')}, ${nightsText(from, to)}`);
export const above = (x) => dec(x || 0).cmp(0) > 0;
export const below = (x) => dec(x || 0).cmp(0) < 0;
export const isManager = (ctx) => ['owner', 'admin', 'supervisor'].includes(String(ctx.user.role ?? '').toLowerCase());
export const guestName = (c) => (c ? [c.FirstName, c.LastName].filter(Boolean).join(' ') || c.Company || '' : '');
export const options = (map) => Object.entries(map).map(([value, label]) => ({ value, label }));

/** A stored entry with its fields at the top. A field called State or Id never collides with these two small names. */
export const flat = (entry) => ({ ...entry.data, id: entry.id, state: entry.state, createdAt: entry.createdAt });

export function useRows(store, type, query) {
  const list = useList(store, type, query);
  return { ...list, rows: list.rows.map(flat), capped: Boolean(list.rows.capped) };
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

// Only the server gives numbers, so an entry made without internet waits for its own.
export const NO_NUMBER = 'Number follows';
export const named = (what, number) => (number ? `${what} ${number}` : `New ${what.toLowerCase()}, number follows`);
/** Inside a sentence. */
export const billOf = (booking) => (booking.Number ? `bill ${booking.Number}` : 'the new bill');
export const numberColumn = (title, key = 'Number') => ({ key, title, value: (r) => r[key] || NO_NUMBER });

/** What is said after a save, with anything the command wants the clerk to know. */
export const said = (title, detail = '', more = {}) => (r) => ({ title, detail: [detail, ...(r?.result?.warnings ?? [])].filter(Boolean).join(' '), ...more });
