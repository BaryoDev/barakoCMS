import { html, Screen, Panel, Stack, Columns, Row, DateInput, Choice, Loading, KeyFigures, KeyFigure, DataTable, Dialog, Button, Notice, CsvExport, useLoad, useKept, useState, dec, sum, money } from '../../../shell/kit.mjs';
import { dayReport } from '../reports.mjs';
import { ofHotel } from '../reports/reading.mjs';
import { CHARGE_KINDS, GIVEN_BACK, flat, plural, named } from './common.mjs';
import { MoneySheet, belowZero, cashRows, dayTitle, isMoney, kindRows, meansName, outsideVat, paymentColumns, percent, slipWords, slipsAreOff } from './money-report.mjs';
import { ReportPrint as PrintSheet, useDay } from './report-kit.mjs';
import { Sums } from './sums.mjs';

const less = (l) => dec(l.StatutoryDiscount || 0).add(dec(l.OtherDiscount || 0)).add(dec(l.LessVat || 0));
const chargeColumns = [
  { key: 'Description', title: 'Charge', wrap: true },
  { key: 'guest', title: 'Guest' },
  { key: 'Kind', title: 'Kind', value: (l) => CHARGE_KINDS[l.Kind] ?? l.Kind },
  { key: 'Gross', title: 'Price', type: 'money', total: true },
  { key: 'less', title: 'Less', type: 'money', total: true, value: (l) => less(l).neg() },
  { key: 'VatAmount', title: 'VAT', type: 'money', total: true },
  { key: 'LineTotal', title: 'Amount', type: 'money', total: true },
];
/** Names may take two lines, so that who approved a price stays in the window. */
const folding = (c) => ({ ...c, render: (row) => html`<span style=${{ whiteSpace: 'normal' }}>${c.value(row)}</span>` });
const priceColumns = [
  { key: 'description', title: 'Charge', wrap: true },
  folding({ key: 'guest', title: 'Guest', value: (p) => p.guest }),
  { key: 'qty', title: 'Quantity', type: 'number' },
  { key: 'price', title: 'Price', type: 'money' },
];
const whoColumns = [folding({ key: 'by', title: 'Written by', value: (p) => p.by || 'Not in the staff list' }), folding({ key: 'approvedBy', title: 'Approved by', value: (p) => p.approvedBy || (p.isListed ? 'Not needed, a price of the list' : 'Nobody') })];
const typedColumns = [...priceColumns, { key: 'amount', title: 'Amount', type: 'money', total: true }, ...whoColumns];
const cheaperColumns = [...priceColumns, { key: 'usual', title: 'Usual', type: 'money' }, { key: 'below', title: 'Below usual', type: 'money', total: true }, ...whoColumns];
const unchargedColumns = [{ key: 'room', title: 'Room' }, { key: 'guest', title: 'Guest' }, { key: 'number', title: 'Bill' }];
const signed = (p) => (GIVEN_BACK.includes(p.Kind) ? dec(p.Amount).neg() : dec(p.Amount));

async function readDay(store, day, shift, ctx) {
  const report = await dayReport(store, { date: day, shift: shift || undefined }, ctx);
  const lines = (await store.list('folioLine', { where: { BusinessDate: day }, state: 'Posted' })).map(flat);
  const ids = [...new Set(lines.map((l) => l.Booking))];
  const names = new Map((await Promise.all(ids.map((id) => store.get(id)))).filter(Boolean).map((b) => [b.id, b.data.GuestName]));
  return { ...report, lines: ofHotel(lines).map((l) => ({ ...l, guest: names.get(l.Booking) ?? '' })) };
}

export function DayReport({ store, ctx, navigate }) {
  const [day, setDay] = useDay(ctx);
  const [shift, setShift] = useKept('shift', '');
  const [entries, setEntries] = useState(null);
  const [printing, setPrinting] = useState(false);
  const read = useLoad(() => (day ? readDay(store, day, shift, ctx) : null), [store, day, shift]);
  const r = read.value;
  const change = (next) => { setShift(''); setDay(next); };
  const see = {
    money: (title, keep = () => true) => setEntries({ title, rows: r.payments.filter(keep), columns: paymentColumns }),
    charges: (title, keep = () => true) => setEntries({ title, rows: r.lines.filter(keep), columns: chargeColumns.filter((c) => r.saysVat || c.key !== 'VatAmount') }),
  };
  return html`<${Screen} title="Hotel day" sub="The daily cash report. Open any figure to see the entries behind it."
    more=${html`<${Button} icon="print" disabled=${!r} onClick=${() => setPrinting(true)}>Print<//><${CsvExport} name=${`hotel-day-${day}`} columns=${paymentColumns} rows=${r?.payments ?? []} label="Save the payments" />`}>
    <${DateInput} label="Day" buttons max=${ctx.businessDate} value=${day} onValue=${change} />
    <${Loading} of=${read}>${() => r && html`<${Stack}>
      ${r.shifts?.length > 1 && html`<${Choice} label="Shift" value=${shift} onValue=${setShift} options=${[{ value: '', label: 'Whole day' }, ...r.shifts.map((s) => ({ value: s.id, label: named('Shift', s.number), note: `${s.drawer}, ${s.cashier}` }))]} />`}
      <${Figures} r=${r} see=${see} />
      <${Columns} min=${340}>
        <${Panel} title="Cash in the drawer"><${Sums} label="Cash" rows=${cashRows(r)} />
          ${r.shifts.filter((s) => slipsAreOff(s) && (!shift || s.id === shift)).map((s) => html`<${Notice} key=${s.id} tone="wait" title=${named('Shift', s.number)}>${slipWords(s)}.<//>`)}
          <${Row}><${Button} onClick=${() => see.money('Cash received and paid out', (p) => p.MethodKind === 'Cash')}>See the cash entries<//><//><//>
        <${Panel} title="Rooms and guests"><${Rooms} r=${r} />
          <${Row}><${Button} onClick=${() => navigate('hotel-desk')}>Go to the front desk<//><//><//>
      <//>
      <${Tables} r=${r} see=${see} />
      <${UnusualPrices} of=${r.unusualPrices} navigate=${navigate} />
    <//>`}<//>
    ${entries && html`<${Entries} ...${entries} navigate=${navigate} onClose=${() => setEntries(null)} />`}
    ${printing && html`<${PrintSheet} name="hotel-day" store=${store} ctx=${ctx} title="Daily cash report" copyOf=${{ id: `${day}:${shift}`, stamp: [r.byMeans, r.vat, r.countedCash] }} sizes onClose=${() => setPrinting(false)}>${(size) => html`<${MoneySheet} report=${{ ...r, shift: shift ? r.shift : null }} title=${dayTitle(day)} small=${size === '80mm'} extra=${[['Rooms and guests', undefined, 'strong'], ...roomRows(r), ...unusualRows(r.unusualPrices)]} />`}<//>`}
  <//>`;
}

function Figures({ r, see }) {
  const taken = r.payments.filter(isMoney);
  return html`<${KeyFigures} label="The day">
    <${KeyFigure} label="Money taken in" type="money" value=${sum(taken.map(signed))} note=${`${plural(taken.length, 'entry', 'entries')}, refunds taken off`} onClick=${() => see.money('Money taken in', isMoney)} />
    <${KeyFigure} label="Charges" type="money" value=${r.vat.total} note=${plural(r.lines.length, 'charge')} onClick=${() => see.charges('Charges')} />
    <${KeyFigure} label="Deposits taken" type="money" value=${r.deposits.taken} note=${`${money(r.deposits.used)} used, ${money(r.deposits.returned)} returned`} onClick=${() => see.money('Deposits', (p) => p.Kind.startsWith('Deposit'))} />
    <${KeyFigure} label="Refunds" type="money" value=${r.refunds} onClick=${() => see.money('Refunds', (p) => p.Kind === 'Refund')} />
  <//>`;
}

function Tables({ r, see }) {
  const kind = (names) => (k) => names[k.kind] ?? k.kind;
  return html`
    <${Panel} title="Money by means"><${DataTable} caption="Money by means" rows=${r.byMeans.filter(isMoney)} rowKey=${(m) => m.means} onOpen=${(m) => see.money(meansName(m), (p) => p.MethodKind === m.means)} empty=${{ title: 'No money on this day' }} columns=${[
      { key: 'means', title: 'Paid by', value: meansName }, { key: 'count', title: 'Entries', type: 'number', total: true }, { key: 'received', title: 'Received', type: 'money', total: true },
      { key: 'paidOut', title: 'Paid out', type: 'money', total: true }, { key: 'net', title: 'Net', type: 'money', total: true }]} /><//>
    ${r.byMeans.some((m) => !isMoney(m)) && html`<${Panel} title="Paid without money"><p>These paid a bill, but no money came in or went out on this day.</p><${DataTable} caption="Paid without money" rows=${r.byMeans.filter((m) => !isMoney(m))} rowKey=${(m) => m.means} onOpen=${(m) => see.money(meansName(m), (p) => p.MethodKind === m.means)} columns=${[
      { key: 'means', title: 'Paid by', value: meansName }, { key: 'count', title: 'Entries', type: 'number' }, { key: 'net', title: 'Amount', type: 'money' }]} /><//>`}
    <${Panel} title="Money by kind"><${DataTable} caption="Money by kind" rows=${kindRows(r)} onOpen=${(k) => see.money(k.title, k.keep)} empty=${{ title: 'No money on this day' }} columns=${[
      { key: 'title', title: 'What' }, { key: 'count', title: 'Entries', type: 'number' }, { key: 'amount', title: 'Amount', type: 'money' }]} /><//>
    <${Panel} title="Charges by kind"><${DataTable} caption="Charges by kind" rows=${r.chargesByKind} rowKey=${(k) => k.kind} onOpen=${(k) => see.charges(kind(CHARGE_KINDS)(k), (l) => l.Kind === k.kind)} empty=${{ title: 'No charges on this day' }} columns=${[
      { key: 'kind', title: 'Charge', value: kind(CHARGE_KINDS) }, { key: 'count', title: 'Entries', type: 'number', total: true }, { key: 'gross', title: 'Price', type: 'money', total: true },
      { key: 'lessVat', title: 'Less VAT', type: 'money', total: true }, { key: 'statutoryDiscount', title: 'Senior, PWD', type: 'money', total: true }, { key: 'otherDiscount', title: 'Other discount', type: 'money', total: true }, { key: 'vat', title: 'VAT', type: 'money', total: true },
      { key: 'total', title: 'Amount', type: 'money', total: true }].filter((c) => r.saysVat || !['vat', 'lessVat'].includes(c.key))} /><//>
    <${Panel} title=${r.saysVat ? 'VAT and discounts' : 'Charges and discounts'}><div style=${{ maxWidth: '460px' }}><${Sums} label=${r.saysVat ? 'VAT' : 'Charges'} rows=${[
      ...(r.saysVat ? [['Sales with VAT, without the VAT', r.vat.vatable], ['VAT', r.vat.vat], ['Sales free of VAT', r.vat.exempt]] : []), outsideVat(r), ['Service charge', r.vat.serviceCharge], ['Total charges', r.vat.total, 'total'],
      r.saysVat && ['VAT taken off for seniors and PWD', r.vat.lessVat, 'note'], ['Senior and PWD discount', r.vat.statutoryDiscount, 'note'], !dec(r.fromTill || 0).isZero() && ['Also on the bills from the till, counted there', r.fromTill, 'note']]} />${belowZero(r.vat, r.saysVat) && html`<p>${belowZero(r.vat, r.saysVat)}</p>`}</div><//>`;
}

/** The whole day, also when one shift is chosen: a price belongs to the bill and not to a drawer. */
function UnusualPrices({ of: { typed, cheaper, uncharged }, navigate }) {
  const table = (caption, rows, columns, title) => html`<h3>${caption}</h3><${DataTable} caption=${caption} rows=${rows} columns=${columns} onOpen=${(p) => navigate('hotel-bill', { id: p.Booking })} openLabel="Open the bill of" empty=${{ title }} />`;
  return html`<${Panel} title="Prices typed by hand and cheaper than usual"><${Stack}>
    <p>Everything written on this day, also for nights to come. Nothing here has to be wrong. Ask about what you do not expect.</p>
    ${table('Typed by hand', typed, typedColumns, 'No price was typed by hand')}
    ${table('Cheaper than usual', cheaper, cheaperColumns, 'No price was below the usual one')}
    ${table('Nights without a charge', uncharged, unchargedColumns, 'Every night of this day is charged')}
  <//><//>`;
}

const unusualRows = ({ typed, cheaper, cheaperTotal, uncharged }) => [
  ['Prices typed by hand and cheaper than usual', undefined, 'strong'], ['Typed by hand', count(typed)], ['Cheaper than usual', count(cheaper)], ['Less than the usual price', money(cheaperTotal)], ['Nights without a charge', count(uncharged)]];

const count = (x) => String(Array.isArray(x) ? x.length : x?.rows?.length ?? x ?? 0);

const roomRows = (r) => [
  ['Rooms occupied', `${r.rooms.occupied} of ${r.rooms.total}`], ['Occupancy', percent(r.rooms.occupancy)], ['Average price of a room', money(r.rooms.averageRate)],
  ['Arrivals', count(r.arrivals)], ['Departures', count(r.departures)], ['In house', count(r.inHouse)]];

function Rooms({ r }) {
  return html`<dl>${roomRows(r).map(([label, value], i) => html`<div key=${label} style=${{ display: 'flex', justifyContent: 'space-between', gap: 'calc(var(--gap) * 2)', padding: '7px 0', borderTop: i ? '1px solid var(--line)' : 'none' }}><dt>${label}</dt><dd>${value}</dd></div>`)}</dl>`;
}

function Entries({ title, rows, columns, navigate, onClose }) {
  const open = (x) => { if (x.Booking) { onClose(); navigate('hotel-bill', { id: x.Booking }); } };
  return html`<${Dialog} open title=${title} size="large" onClose=${onClose} footer=${html`<${Button} main onClick=${onClose}>Close<//>`}>
    <${DataTable} caption=${title} columns=${columns} rows=${rows} onOpen=${open} openLabel="Open the bill of" empty=${{ title: 'No entries' }} />
  <//>`;
}
