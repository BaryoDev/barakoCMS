import { html, dec, money } from '../../../shell/kit.mjs';
import { agentCommission, bookingsBySource, roomRevenue } from '../reports.mjs';
import { SOURCES, numberColumn, plural } from './common.mjs';
import { percent } from './money-report.mjs';
import { ReportPrint as PrintSheet, ReportScreen } from './report-kit.mjs';

const sold = (first, available) => (v) => [
  ...first, { key: 'nightsSold', title: 'Nights sold', type: 'number', total: v.nightsSold }, { key: 'available', title: 'To sell', type: 'number', value: (r) => available(r, v), total: true },
  { key: 'occupancy', title: 'Occupancy', value: (r) => percent(r.occupancy), total: percent(v.occupancy) }, { key: 'revenue', title: 'Room revenue', type: 'money', total: v.revenue }, ...(v.saysVat ? [{ key: 'netRevenue', title: 'Without VAT', type: 'money', total: v.netRevenue }] : []), { key: 'extras', title: 'Extras', type: 'money', total: v.extras },
  { key: 'averageRate', title: 'Average', type: 'money', total: v.averageRate }];

export const RoomRevenue = ({ store, ctx }) => html`<${ReportScreen} ...${{ store, ctx }} title="Room revenue" name="room-revenue" load=${roomRevenue} intro="What the rooms bring, each night on its own day. Nights still to come are in it as they are booked now."
  print=${(p) => html`<${PrintSheet} name="room-revenue" ...${p} />`}
  figures=${(v) => [{ label: 'Room revenue', value: v.revenue, type: 'money', note: `${v.saysVat ? 'With VAT, after discounts' : 'After discounts'}${v.toCome.nights ? `. ${money(v.toCome.revenue)} of it is still to come` : ''}`, onPaper: v.toCome.nights && ['Of this still to come', money(v.toCome.revenue)] }, { label: 'Nights sold', value: v.nightsSold, note: v.toCome.nights ? `${v.toCome.nights} still to come` : undefined, onPaper: v.toCome.nights && ['Of these still to come', String(v.toCome.nights)] }, { label: 'Occupancy', value: percent(v.occupancy) }, { label: 'Extras', value: v.extras, type: 'money', note: 'Extra beds and breakfasts, late check-outs' }, { label: 'Average price of a night', value: v.averageRate, type: 'money' }, (v.functions.days !== 0 || v.functions.revenue !== 0) && { label: 'Function rooms', value: v.functions.revenue, type: 'money', note: `${plural(v.functions.days, 'day')}. Not in the other figures` }].filter(Boolean)}
  tabs=${[
    { id: 'room', title: 'By room', rows: (v) => v.byRoom, columns: sold([{ key: 'room', title: 'Room' }, { key: 'type', title: 'Type' }], (r, v) => (r.id === 'none' ? 0 : v.days)) },
    { id: 'type', title: 'By type', rows: (v) => v.byType, columns: sold([{ key: 'type', title: 'Type' }, { key: 'rooms', title: 'Rooms', type: 'number', total: true }], (r, v) => v.days * r.rooms) }]} />`;

export const AgentReport = ({ store, ctx, navigate }) => html`<${ReportScreen} ...${{ store, ctx }} title="Agent commission" name="agent-commission" load=${agentCommission} intro="For guests who arrived on these days, from their bills as they stand now."
  figures=${(v) => [{ label: 'Commission in all', value: v.total, type: 'money' }, { label: 'Bookings', value: v.rows.length }]}
  tabs=${[
    { id: 'agent', title: 'By agent', rows: (v) => v.totals.map((t) => ({ ...t, id: t.agent })), columns: () => [{ key: 'agentName', title: 'Agent' }, { key: 'bookings', title: 'Bookings', type: 'number', total: true }, { key: 'charges', title: 'Charges', type: 'money', total: true }, { key: 'commission', title: 'Commission', type: 'money', total: true }] },
    { id: 'booking', title: 'By booking', rows: (v) => v.rows.map((r) => ({ ...r, id: r.booking })), onOpen: (r) => navigate('hotel-bill', { id: r.booking }), openLabel: 'Open the bill of', columns: () => [
      { key: 'guest', title: 'Guest' }, numberColumn('Bill', 'number'), { key: 'agentName', title: 'Agent' }, { key: 'arrival', title: 'Arrived', type: 'date' }, { key: 'nights', title: 'Nights', type: 'number', total: true }, { key: 'charges', title: 'Charges', type: 'money', total: true },
      { key: 'agreed', title: 'Agreed', value: (r) => [dec(r.percent).isZero() ? '' : `${dec(r.percent)}%`, dec(r.amount).isZero() ? '' : `PHP ${dec(r.amount).toFixed(2)}`].filter(Boolean).join(' and ') }, { key: 'commission', title: 'Commission', type: 'money', total: true }] }]} />`;

export const SourceReport = ({ store, ctx }) => html`<${ReportScreen} ...${{ store, ctx }} title="Where bookings come from" name="booking-sources" load=${bookingsBySource} intro="Guests who arrive on these days, by how they booked."
  rows=${(v) => v.rows.map((r) => ({ ...r, id: r.source }))} sort="-bookings" columns=${(v) => [
    { key: 'source', title: 'Booked by', value: (r) => SOURCES.find((s) => s.value === r.source)?.label ?? r.source }, { key: 'bookings', title: 'Bookings', type: 'number', total: v.totals.bookings }, { key: 'nights', title: 'Nights', type: 'number', total: v.totals.nights },
    { key: 'charges', title: 'Charges', type: 'money', total: v.totals.charges }, { key: 'cancelled', title: 'Cancelled', type: 'number', total: true }, { key: 'noShow', title: 'No show', type: 'number', total: true }]} />`;
