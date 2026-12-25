import { html, Button, Columns, DataTable, DateInput, DateRange, KeyFigure, KeyFigures, Loading, Notice, Panel, Screen, Select, SheetRows, Stack, StatusTag, Tabs, dec, money, qty, showDate, useKept, useList, useLoad, useState } from '../../../shell/kit.mjs';
import { sortRows } from '../../../shell/table.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { useReportDay, useReportRange } from '../../shared/report-days.mjs';
import { cashRows } from '../../hotel/screens/money-report.mjs';
import { NO_NUMBER, above, flat, plural, seesShop, withoutVat } from './common.mjs';
import { overShortWords } from './shift-data.mjs';
import { dayFor, tillSales } from './report-data.mjs';

const share = (part, whole) => (dec(whole || 0).isZero() ? '' : `${qty(dec(part).div(dec(whole)).mul(100).round(1))}%`);

function dayRows(v) {
  const s = v.vatSummary;
  return [
    ['Gross sales', v.gross], ['Discount by law', dec(s.statutoryDiscount).neg()], ['Other discount', dec(s.otherDiscount).neg()], above(s.lessVat) && ['VAT taken off', dec(s.lessVat).neg()], ['Sales', v.total, 'total'],
    ...(v.saysVat ? [['VAT', dec(v.vat).neg()], ['Net sales', v.net, 'total'], ['VAT sales in it', s.vatable, 'note'], ['VAT-exempt sales in it', dec(s.exempt).add(dec(s.zeroRated)), 'note']] : []),
    ...(v.isOwn ? [] : [['Cost of goods', dec(v.cost).neg()], [`Gross profit${share(v.profit, v.net) && `, ${share(v.profit, v.net)} of ${v.saysVat ? 'net sales' : 'sales'}`}`, v.profit, 'total']]),
  ].filter(Boolean);
}
const paidRows = (v) => [...v.ways, ...(v.rest.isZero() ? [] : [['Paid earlier as deposits', v.rest]]), ['Sales', v.total, 'total']];
/** Only what is over or short is added up here: the cash of one shift is mostly the opening cash of the next. */
const shiftColumns = [
  { key: 'number', title: 'Shift', value: (r) => r.number ?? NO_NUMBER }, { key: 'cashier', title: 'Cashier' }, { key: 'drawer', title: 'Drawer' }, { key: 'expected', title: 'Cash expected', type: 'money' }, { key: 'counted', title: 'Counted', type: 'money' },
  { key: 'overShort', title: 'Over or short', type: 'money', total: true }, { key: 'state', title: 'Result', value: (d) => (d.state === 'Open' ? 'Still open' : overShortWords(d.overShort)) },
];

const asText = (rows) => rows.filter(Boolean).map(([label, amount, look]) => [label, money(amount), look === 'total' ? 'strong' : look]);

export function TillDay({ store, ctx, navigate }) {
  const [date, setDate, note] = useReportDay(ctx);
  const [cashier, setCashier] = useKept('cashier', '');
  const [printing, setPrinting] = useState(false);
  const all = seesShop(ctx.user);
  const staff = useList(store, 'staff').rows.map(flat);
  const read = useLoad(() => (date ? dayFor(store, ctx.user, { date, cashier: cashier || null }) : null), [store, date, cashier]);
  const v = read.value;
  return html`<${Screen} title="Till day" sub=${all ? 'What was sold at the till on one day.' : 'What you sold at the till on one day.'} more=${html`<${Button} icon="print" disabled=${!v?.isLinked} onClick=${() => setPrinting(true)}>Print<//>`}>
    <${Columns} min=${280}><${DateInput} label="Day" buttons value=${date} onValue=${setDate} />${all && html`<${Select} label="Cashier" value=${cashier} onValue=${setCashier} options=${[{ value: '', label: 'All cashiers' }, ...staff.map((s) => ({ value: s.id, label: s.Name }))]} />`}<//>
    ${note}
    <${Loading} of=${read}>${() => v && (v.isLinked ? html`<${DayOnScreen} v=${v} navigate=${navigate} />`
      : html`<${Notice} tone="wait" title="Your sales cannot be found">Your sign-in is not linked to your name in the staff list. Ask the owner: Setup, Staff says how it is linked.<//>`)}<//>
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="till-day" title="Till day" onClose=${() => setPrinting(false)}>${() => html`<${DayOnPaper} v=${v} />`}<//>`}
  <//>`;
}

function DayOnScreen({ v, navigate }) {
  const title = v.isOwn ? 'Your sales' : 'Sales and profit';
  return html`<${Stack}>
    ${v.capped && html`<${Notice} tone="wait" title="This day has too many entries to read at once">These figures are not complete.<//>`}
    <${KeyFigures} label="The day"><${KeyFigure} label="Sales" type="money" value=${v.total} note=${`${plural(v.sales, 'sale')}, ${qty(v.items)} items`} />${v.saysVat && html`<${KeyFigure} label="Net sales" type="money" value=${v.net} />`}
      ${!v.isOwn && html`<${KeyFigure} label="Gross profit" type="money" value=${v.profit} note=${share(v.profit, v.net)} />`}<${KeyFigure} label="Voided" type="money" value=${v.voided.amount} note=${plural(v.voided.count, 'sale')} /><//>
    <${Columns} min=${320}>
      <${Panel} title=${v.cashier && !v.isOwn ? `Sales of ${v.cashier}` : title}><${Sums} label=${title} rows=${dayRows(v)} />${v.returns > 0 && html`<p class="hint">${plural(v.returns, 'return')} of ${money(v.returned)} taken off already.</p>`}<//>
      <${Panel} title="How the sales were paid"><${Sums} label="How the sales were paid" rows=${paidRows(v)} />${v.collected !== null && above(v.collected) && html`<p class="hint">Also collected from customer accounts: ${money(v.collected)}. That belongs to earlier sales.</p>`}<//>
    <//>
    ${v.cash && v.shifts.length > 0 && html`<${Panel} title="Cash in the drawers"><${Sums} label="Cash in the drawers" rows=${cashRows(v.cash)} /><//>`}
    <${Panel} title=${v.isOwn ? 'Your shifts of the day' : 'Shifts of the day'}><${DataTable} caption="Shifts of the day" columns=${shiftColumns} rows=${v.shifts} onOpen=${(s) => navigate('pos-shift', { id: s.id })} empty=${{ title: v.isOwn ? 'You opened no shift on this day' : 'No shift was opened on this day' }} /><//>
  <//>`;
}

/** Side by side, so that a day fits one page. */
const Beside = ({ children }) => html`<div style=${{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: '4px 32px', alignItems: 'start' }}>${children}</div>`;

function DayOnPaper({ v }) {
  return html`<${Stack} tight>
    <${Beside}>
      <${SheetRows} rows=${[['Day', showDate(v.date)], ['Cashier', v.cashier ?? 'All'], ['Number of sales', String(v.sales)], ['Items sold', qty(v.items)], [`Voided (${v.voided.count})`, money(v.voided.amount)], v.returns > 0 && [`Returns (${v.returns}), taken off already`, money(v.returned)]]} />
      <${SheetRows} rows=${asText(paidRows(v))} />
      <${SheetRows} rows=${asText(dayRows(v))} />
      ${v.cash && v.shifts.length > 0 && html`<${SheetRows} rows=${asText(cashRows(v.cash))} />`}
    <//>
    ${v.shifts.length > 0 && html`<${PaperTable} columns=${shiftColumns} rows=${v.shifts} />`}
  <//>`;
}

const sumOf = (key, title) => ({ key, title, type: 'money', total: true });
const MONEY = [sumOf('gross', 'Gross'), sumOf('less', 'Less'), sumOf('vat', 'VAT'), sumOf('net', 'Net'), sumOf('cost', 'Cost'), sumOf('profit', 'Profit')];
const COUNTS = (all) => [{ key: 'sales', title: 'Sales', type: 'number', total: all.sales }];
const ofNet = (all) => ({ key: 'percent', title: 'Profit %', value: (r) => share(r.profit, r.net), total: share(all.profit, all.net) });

const TABS = [
  { id: 'cashier', title: 'By cashier', rows: (v) => v.cashiers, sort: '-net', columns: (v) => [{ key: 'name', title: 'Cashier' }, ...COUNTS(v.all), { key: 'items', title: 'Items', type: 'qty', total: true }, ...MONEY] },
  { id: 'method', title: 'By payment method', rows: (v) => v.methods, columns: (v) => [{ key: 'method', title: 'Paid by', sort: false }, { key: 'cashier', title: 'Cashier', sort: false }, { key: 'count', title: 'Payments', type: 'number', sort: false, total: v.methods.filter((r) => r.isSubtotal).reduce((n, r) => n + r.count, 0) }, { key: 'amount', title: 'Amount', type: 'money', sort: false, total: v.all.total }] },
  { id: 'item', title: 'By item', rows: (v) => v.items, sort: '-total', columns: (v) => [
    { key: 'code', title: 'Code' }, { key: 'name', title: 'Item' }, { key: 'qty', title: 'Quantity', type: 'qty' }, { key: 'unit', title: 'Unit' }, sumOf('total', 'Sales'), sumOf('net', 'Net'),
    { ...sumOf('cost', 'Cost'), render: (r) => (r.noCost ? html`<${StatusTag} tone="wait">No cost set<//>` : money(r.cost)) }, sumOf('profit', 'Profit'), ofNet(v.all), { key: 'onHand', title: 'On hand now', type: 'qty' }, sumOf('vat', 'VAT'), { key: 'category', title: 'Category' }] },
  { id: 'day', title: 'By day', rows: (v) => v.days, sort: 'date', columns: () => [{ key: 'date', title: 'Day', type: 'date' }, { key: 'sales', title: 'Sales', type: 'number', total: true }, ...MONEY] },
];

export function TillSales({ store, ctx }) {
  const [range, setRange, note] = useReportRange(ctx);
  const [tab, setTab] = useKept('tab', 'cashier');
  const [printing, setPrinting] = useState(false);
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(() => (ready ? tillSales(store, range) : null), [store, range.from, range.to]);
  const v = read.value;
  const now = TABS.find((t) => t.id === tab);
  const rows = v ? now.rows(v) : [];
  const columns = v ? withoutVat(now.columns(v), v.saysVat) : [];
  return html`<${Screen} title="Till sales" wide sub="The same sales, added up in four ways." more=${html`<${Button} icon="print" disabled=${!v} onClick=${() => setPrinting(true)}>Print<//>`}>
    <${DateRange} label="Days" value=${range} onValue=${setRange} />
    ${note}
    <${Loading} of=${read}>${() => v && html`<${Stack}>
      <${KeyFigures} label="These days"><${KeyFigure} label="Sales" type="money" value=${v.all.total} note=${plural(v.all.sales, 'sale')} />${v.saysVat && html`<${KeyFigure} label="Net sales" type="money" value=${v.all.net} />`}<${KeyFigure} label="Gross profit" type="money" value=${v.all.profit} note=${share(v.all.profit, v.all.net)} /><//>
      <${Tabs} label="Till sales" tabs=${TABS.map(({ id, title }) => ({ id, title }))} value=${tab} onValue=${setTab}>
        <${ListTable} key=${tab} caption=${now.title} file=${`till-sales-${tab}-${range.from}-to-${range.to}`} search=${tab === 'item'} columns=${columns} rows=${rows} sort=${now.sort} capped=${v.capped} rowTone=${(r) => (r.isSubtotal ? 'info' : '')} empty=${{ title: 'No sales on these days', body: 'Choose other days to see more.' }} />
      <//>
    <//>`}<//>
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="till-sales" title=${`Till sales, ${now.title.toLowerCase()}`} onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Days', `${showDate(range.from)} to ${showDate(range.to)}`], ['Sales', money(v.all.total)], v.saysVat && ['Net sales', money(v.all.net)], ['Gross profit', money(v.all.profit)]]} /><${PaperTable} columns=${columns} rows=${sortRows(rows, columns, now.sort)} totals=${!v.capped} /><//>`}<//>`}
  <//>`;
}
