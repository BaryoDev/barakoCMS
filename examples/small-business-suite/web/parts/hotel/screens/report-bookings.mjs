import { html, Screen, Stack, Columns, Row, Button, DateRange, Select, TextInput, Loading, SheetRows, useEffect, useLoad, useKept, useState, dec, money, showDate } from '../../../shell/kit.mjs';
import { PaperTable } from './paper-table.mjs';
import { pastBookings, salesByBooking } from '../reports.mjs';
import { BOOKING_STATUS, inUse, plural, useLists, numberColumn } from './common.mjs';
import { ListTable } from './list-table.mjs';
import { ReportPrint as PrintSheet, ReportScreen } from './report-kit.mjs';

const added = (key, title, totals) => ({ key, title, type: 'money', total: totals?.[key] ?? false });
const roomsText = { key: 'rooms', title: 'Room', value: (r) => r.rooms.filter(Boolean).join(', ') };
const blank = { from: '', to: '', state: '', room: '', agent: '' };
const FEW = 200;
const MANY = 5000;

const columns = (totals) => [
  { key: 'GuestName', title: 'Guest' }, numberColumn('Bill'), { key: 'Arrival', title: 'Arrives', type: 'date' }, { key: 'Departure', title: 'Leaves', type: 'date' }, { key: 'nights', title: 'Nights', type: 'number', total: totals?.nights ?? false }, roomsText,
  { key: 'state', title: 'Status', value: (r) => BOOKING_STATUS[r.state]?.label ?? r.state }, added('balance', 'Left to pay', totals), added('charges', 'Charges', totals), added('discounts', 'Discounts', totals), added('paid', 'Paid', totals)];

/** Every booking ever made. Without dates it shows the newest ones, and a search looks through all of them. */
export function Bookings({ store, ctx, navigate }) {
  const lists = useLists(store, ['room', 'agent']);
  const [only, setOnly] = useKept('only', blank);
  const [typed, setTyped] = useKept('typed', '');
  const [search, setSearch] = useKept('search', '');
  const [many, setMany] = useKept('many', false);
  const [printing, setPrinting] = useState(false);
  useEffect(() => { const timer = setTimeout(() => setSearch(typed.trim()), 300); return () => clearTimeout(timer); }, [typed]);
  const wrongWay = only.from && only.to && only.to < only.from;
  const asked = JSON.stringify([only, search, many]);
  const read = useLoad(async () => (wrongWay ? null : { ...await pastBookings(store, { ...only, search, limit: many ? MANY : FEW }), asked }), [store, asked]);
  const v = read.value;
  // While the answer to a new question is on its way, the list still shows the old one. That must not get on paper.
  const isOld = v?.asked !== asked;
  const more = v && v.found > v.rows.length;
  const set = (patch) => setOnly({ ...only, ...patch });
  const pick = (rows, title) => [{ value: '', label: title }, ...rows];
  const filtered = search || Object.values(only).some(Boolean);
  const when = only.from || only.to ? `${only.from ? showDate(only.from) : 'The first'} to ${only.to ? showDate(only.to) : 'the last'}` : 'Any day';
  return html`<${Screen} wide title="All bookings" sub="Every booking, past ones too." more=${html`<${Button} icon="print" disabled=${!v || isOld} onClick=${() => setPrinting(true)}>Print<//>`}>
    <${TextInput} label="Search" value=${typed} onValue=${setTyped} placeholder="Guest, bill number, phone or event" />
    <${DateRange} label="Arriving" value=${only} onValue=${set} />
    <${Columns} min=${180}>
      <${Select} label="Status" value=${only.state} onValue=${(state) => set({ state })} options=${pick(Object.entries(BOOKING_STATUS).map(([value, s]) => ({ value, label: s.label })), 'Any status')} />
      <${Select} label="Room" value=${only.room} onValue=${(room) => set({ room })} options=${pick((lists.value?.room ?? []).map((r) => ({ value: r.id, label: r.Code })), 'Any room')} />
      ${inUse(lists.value?.agent ?? []).length > 0 && html`<${Select} label="Agent" value=${only.agent} onValue=${(agent) => set({ agent })} options=${pick(lists.value.agent.map((a) => ({ value: a.id, label: a.Name })), 'Any agent')} />`}
    <//>
    ${(filtered || typed) && html`<${Row}><${Button} quiet onClick=${() => { setOnly(blank); setTyped(''); }}>Clear the search<//><//>`}
    <${Loading} of=${read}>${() => v && html`<${Stack}>
      <p role="status">${isOld ? 'Searching...' : plural(v.found, 'booking')}</p>
      <${ListTable} caption="Bookings" search=${false} file="bookings" capped=${more && 'Search, or choose days of arrival, to find the others.'} columns=${columns(v.totals)} rows=${v.rows} onOpen=${(r) => navigate('hotel-bill', { id: r.id })} openLabel="Open the bill of"
        empty=${filtered ? { title: 'No booking matches', body: 'Type less, or clear the search.' } : { title: 'No bookings yet' }} />
      ${more && !many && html`<${Row}><${Button} onClick=${() => setMany(true)}>${v.found > MANY ? `Show the newest ${MANY}` : `Show all ${v.found}`}<//><//>`}
    <//>`}<//>
    ${printing && html`<${PrintSheet} name="bookings-list" store=${store} ctx=${ctx} title="Bookings" onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Arriving', when], ['Bookings', more ? `The newest ${v.rows.length} of ${v.found}, without totals` : String(v.found)]]} /><${PaperTable} columns=${columns(v.totals)} rows=${v.rows} /><//>`}<//>`}
  <//>`;
}

const isSome = (amount) => !dec(amount || 0).isZero();
const negative = (key, title, valueOf, total) => ({ key, title, type: 'money', value: (r) => valueOf(r).neg(), total: valueOf(total).neg() });
const givenBack = (v) => negative('refunds', 'Given back', (r) => dec(r.refunds), v.totals);
/** Few enough to be read on paper: what was taken off is one column, added up by kind below the table, and a column without any amount is left out. */
const paperColumns = (v) => [
  { key: 'guest', title: 'Guest and bill', value: (r) => `${r.GuestName}, ${numberColumn('Bill').value(r)}`, paperWidth: 2.5 }, { key: 'checkedOut', title: 'Checked out', type: 'date' }, { key: 'nights', title: 'Nights', type: 'number', total: v.totals.nights, paperWidth: 0 }, added('gross', 'Price', v.totals),
  negative('less', 'Less', (r) => dec(r.lessVat).add(dec(r.statutoryDiscount)).add(dec(r.otherDiscount)), v.totals), added('charges', 'Charges', v.totals), added('received', 'Received', v.totals),
  isSome(v.totals.refunds) && givenBack(v), v.rows.some((r) => isSome(r.onCredit)) && added('onCredit', 'On account', v.totals), v.rows.some((r) => isSome(r.balance)) && added('balance', 'Left to pay', v.totals)].filter(Boolean);

export const BookingSales = ({ store, ctx, navigate }) => html`<${ReportScreen} ...${{ store, ctx }} title="Sales by booking" name="booking-sales" load=${salesByBooking} intro="Guests who checked out on these days, each once with the whole bill."
  print=${(p) => html`<${PrintSheet} name="booking-sales" ...${p} />`}
  figures=${(v) => [{ label: 'Charges', value: v.totals.charges, type: 'money', note: plural(v.totals.bookings, 'booking') }, v.saysVat && { label: 'VAT', value: v.totals.vat, type: 'money' }, { label: 'Discount by law', value: v.totals.statutoryDiscount, type: 'money' }, { label: 'Paid', value: v.totals.paid, type: 'money', note: isSome(v.totals.refunds) ? `${money(v.totals.refunds)} given back is taken off` : undefined }].filter(Boolean)}
  onOpen=${(r) => navigate('hotel-bill', { id: r.id })} openLabel="Open the bill of" empty=${{ title: 'Nobody checked out on these days', body: 'Choose other days to see more.' }}
  extra=${(v) => html`<${SheetRows} rows=${[v.saysVat && ['VAT taken off', money(v.totals.lessVat)], ['Discount by law', money(v.totals.statutoryDiscount)], ['Other discount', money(v.totals.otherDiscount)]]} />`} paper=${paperColumns} columns=${(v) => [
    { key: 'GuestName', title: 'Guest' }, numberColumn('Bill'), { key: 'checkedOut', title: 'Checked out', type: 'date' }, { key: 'nights', title: 'Nights', type: 'number', total: v.totals.nights }, added('gross', 'Price', v.totals),
    added('lessVat', 'VAT taken off', v.totals), added('statutoryDiscount', 'Discount by law', v.totals), added('otherDiscount', 'Other discount', v.totals), added('vat', 'VAT', v.totals), added('charges', 'Charges', v.totals), added('received', 'Received', v.totals),
    givenBack(v), added('onCredit', 'On account', v.totals), added('balance', 'Left to pay', v.totals)].filter((c) => v.saysVat || !['vat', 'lessVat'].includes(c.key))} />`;
