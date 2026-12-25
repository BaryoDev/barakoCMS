import { html, Button, Checkbox, Choice, Loading, Notice, SheetRows, Stack, StatusTag, qty, showDate, useLoad, useKept, useState } from '../../../shell/kit.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { Page, numberColumn, plural } from './common.mjs';
import { readExpiry } from './data.mjs';
import { List } from './list.mjs';

const SOON = 30;
const SHOW = { all: () => true, soon: (r) => r.days >= 0 && r.days <= SOON, past: (r) => r.days < 0 };
const daysWords = ({ days }) => (days < 0 ? `${plural(-days, 'day')} ago` : days === 0 ? 'Today' : plural(days, 'day'));
const toneOf = ({ days }) => (days < 0 ? 'bad' : days <= SOON ? 'wait' : null);
const DaysLeft = ({ row }) => (toneOf(row) ? html`<${StatusTag} tone=${toneOf(row)}>${daysWords(row)}<//>` : daysWords(row));

const columns = [
  { key: 'expires', title: 'Expires on', type: 'date' }, { key: 'days', title: 'Days left', type: 'number', render: (r) => html`<${DaysLeft} row=${r} />` }, { key: 'name', title: 'Item', wrap: true }, { key: 'lot', title: 'Lot' },
  { key: 'qty', title: 'Delivered', type: 'qty' }, { key: 'unit', title: 'Unit' }, { key: 'onHand', title: 'On hand, all lots', type: 'qty', render: (r) => `${qty(r.onHand)} ${r.smallest}` },
  { key: 'supplier', title: 'Supplier', desk: true }, { ...numberColumn('Delivery', 'number'), desk: true }, { key: 'delivered', title: 'Delivered on', type: 'date', desk: true }, { key: 'place', title: 'Place', desk: true }, { key: 'code', title: 'Code', nowrap: true, desk: true }, { key: 'smallest', title: 'Counted in', desk: true },
];
const ON_PAPER = ['expires', 'days', 'name', 'lot', 'qty', 'unit', 'onHand', 'supplier', 'number'];
const PLAIN = 'This list shows what was delivered. It does not know which pieces were sold since, so look at the dates on the shelf.';

/** Delivered goods by expiry date. Stock is not kept by lot, so it never says how many of a lot are left. */
export function Expiry({ store, ctx, navigate }) {
  const [show, setShow] = useKept('show', 'all');
  const [gone, setGone] = useKept('gone', false);
  const [printing, setPrinting] = useState(false);
  const read = useLoad(() => readExpiry(store, ctx.businessDate), [store, ctx.businessDate]);
  const every = read.value?.rows ?? [];
  const left = every.filter((r) => gone || r.onHand > 0);
  const rows = left.filter(SHOW[show]);
  const count = (id) => plural(left.filter(SHOW[id]).length, 'line');
  return html`<${Page} title="Expiry dates" sub="Delivered goods, the first to expire on top" more=${html`<${Button} icon="print" disabled=${rows.length === 0} onClick=${() => setPrinting(true)}>Print<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      <${Notice} tone="info">${PLAIN}<//>
      <${Choice} label="Show" hideLabel value=${show} onValue=${setShow} options=${[{ value: 'all', label: 'All', note: count('all') }, { value: 'soon', label: `Within ${SOON} days`, note: count('soon') }, { value: 'past', label: 'Expired', note: count('past') }]} />
      <${Checkbox} label="Also goods of which none are left" value=${gone} onValue=${setGone} />
      <${List} key=${show} file=${`expiry-dates-${ctx.businessDate}`} caption="Expiry dates" columns=${columns} rows=${rows} capped=${read.value.capped} sort="expires" onOpen=${(r) => navigate('inventory-receipt', { id: r.receipt })} openLabel="Open the delivery of"
        empty=${every.length === 0 ? { title: 'No expiry date was written yet', body: 'Receive a delivery and tick "Write lot numbers and expiry dates".' } : { title: 'Nothing here', body: 'Choose All to see the rest.' }} />
    <//>`}<//>
    ${printing && html`<${ReportPrint} name="expiry-dates" store=${store} ctx=${ctx} title="Expiry dates" onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Counted from', showDate(ctx.businessDate)]]} /><p>${PLAIN}</p>
      <${PaperTable} columns=${columns.filter((c) => ON_PAPER.includes(c.key))} rows=${rows} totals=${false} /><//>`}<//>`}
  <//>`;
}
