import { html, daysBetween } from '../../../shell/kit.mjs';
import { arrivals, departures, guestLedger, inHouse } from '../reports.mjs';
import { BOOKING_STATUS, numberColumn } from './common.mjs';
import { ReportScreen } from './report-kit.mjs';

const status = { key: 'state', title: 'Status', value: (r) => BOOKING_STATUS[r.state]?.label ?? r.state };
const columns = () => [
  { key: 'GuestName', title: 'Guest' }, numberColumn('Bill'), { key: 'rooms', title: 'Room', value: (r) => r.rooms.join(', ') }, { key: 'Phone', title: 'Phone' }, { key: 'Arrival', title: 'Arrives', type: 'date' }, { key: 'Departure', title: 'Leaves', type: 'date' },
  { key: 'nights', title: 'Nights', type: 'number', value: (r) => daysBetween(r.Arrival, r.Departure) }, { key: 'people', title: 'Guests', type: 'number', value: (r) => (r.Adults ?? 0) + (r.Children ?? 0), total: true }, { key: 'balance', title: 'Left to pay', type: 'money', total: true }, status];
const paper = ['GuestName', 'rooms', 'Phone', 'Arrival', 'Departure', 'people', 'balance', 'state'];

async function guestsOf(store, day, ctx) {
  const [coming, going, inside] = await Promise.all([arrivals, departures, inHouse].map((report) => report(store, day, ctx)));
  return { coming: coming.rows, going: going.rows, inside: inside.rows, capped: coming.capped || going.capped || inside.capped };
}

export function GuestLists({ store, ctx, navigate }) {
  const tab = (id, title, none) => ({ id, title, columns, paper, rows: (v) => v[id], count: (v) => v[id].length, onOpen: (r) => navigate('hotel-bill', { id: r.id }), openLabel: 'Open the bill of', empty: { title: none } });
  return html`<${ReportScreen} ...${{ store, ctx }} title="Guests of the day" name="guests-of-the-day" by="day" load=${guestsOf} intro="Who arrives, who leaves and who stays, on any day."
    tabs=${[tab('coming', 'Arrivals', 'Nobody arrives on this day'), tab('going', 'Departures', 'Nobody leaves on this day'), tab('inside', 'In house', 'Nobody is in house on this day')]} />`;
}

export const GuestLedger = ({ store, ctx, navigate }) => html`<${ReportScreen} ...${{ store, ctx }} title="Guest ledger" name="guest-ledger" by="day" load=${guestLedger} intro="What every guest still owes at the end of a day, and the deposits you hold."
  figures=${(v) => [{ label: 'Owed in all', value: v.totals.balance, type: 'money' }, { label: 'Deposits held', value: v.totals.depositHeld, type: 'money' }, ...v.ages.slice(1).map((a) => ({ label: a.bucket, value: a.balance, type: 'money' }))]}
  rows=${(v) => v.rows.map((r) => ({ ...r, id: r.booking }))} onOpen=${(r) => navigate('hotel-bill', { id: r.booking })} openLabel="Open the bill of" empty=${{ title: 'Nobody owes anything on this day' }} paper=${['guest', 'number', 'departure', 'bucket', 'charges', 'paid', 'depositHeld', 'balance']} columns=${() => [
    { key: 'guest', title: 'Guest' }, numberColumn('Bill', 'number'), status, { key: 'departure', title: 'Leaves', type: 'date' }, { key: 'bucket', title: 'Late' }, { key: 'charges', title: 'Charges', type: 'money', total: true }, { key: 'paid', title: 'Paid', type: 'money', total: true },
    { key: 'depositHeld', title: 'Deposit held', type: 'money', total: true }, { key: 'balance', title: 'Owed', type: 'money', total: true }]} />`;
