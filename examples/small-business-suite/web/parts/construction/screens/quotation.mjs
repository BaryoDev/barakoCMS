import { html, Dialog, Loading, SheetRows, SheetTable, money, showDate, useLoad } from '../../../shell/kit.mjs';
import { quotation } from '../reports.mjs';
import { Paper, Signatures, percentOf } from './common.mjs';

const columns = [
  { key: 'itemNo', title: 'Item' }, { key: 'description', title: 'Work' }, { key: 'qty', title: 'Quantity', type: 'qty' }, { key: 'unit', title: 'Unit' }, { key: 'unitPrice', title: 'Price of one', type: 'money' }, { key: 'amount', title: 'Amount', type: 'money', total: true },
];

/** What the client is given: the work and the prices, no costs. */
export function QuotationPaper({ store, ctx, estimate, onClose }) {
  const read = useLoad(() => quotation(store, { estimate }), [store, estimate]);
  const data = read.value;
  if (!data) return html`<${Dialog} open title="Quotation" size="small" onClose=${onClose}><${Loading} of=${read}>${() => null}<//><//>`;
  const { project } = data;
  return html`<${Paper} ...${{ store, ctx, onClose }} name="quotation" title=${data.kind === 'Variation' ? 'Variation order' : 'Quotation'} number=${data.number}>
    <${SheetRows} rows=${[data.state === 'Draft' && ['Draft, not given to the client yet', undefined, 'strong'], ['Date', showDate(data.date)], ['For', project.client], ['Project', project.name], project.location && ['Place', project.location], ['Title', data.title]].filter(Boolean)} />
    ${data.divisions.map((division) => html`<h3 key=${division.name}>${division.name}</h3><${SheetTable} columns=${columns} rows=${division.rows} />`)}
    <${SheetRows} rows=${[['Total price', money(data.total, { currency: true }), 'strong'], [data.vatRate > 0 ? `The prices include VAT of ${percentOf(data.vatRate)}%.` : 'No VAT is added.', undefined, 'note'], data.validUntil && ['The price is good until', showDate(data.validUntil)]].filter(Boolean)} />
    ${data.terms && html`<h3>Terms</h3><p style=${{ whiteSpace: 'pre-line' }}>${data.terms}</p>`}
    <${Signatures} names=${['Offered by', 'Accepted by the client, date']} />
  <//>`;
}
