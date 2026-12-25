import { html, Button, Choice, DateRange, Loading, Stack, StatusTag, useLoad, useKept } from '../../../shell/kit.mjs';
import { useDays } from '../../hotel/screens/report-kit.mjs';
import { Page, numberColumn } from './common.mjs';
import { readReceipts } from './data.mjs';
import { List } from './list.mjs';

export const receiptWords = (r) => (r.isReturn ? 'Sent back' : r.someBack ? 'Part sent back' : 'Received');
export const ReceiptTag = ({ receipt }) => html`<${StatusTag} tone=${receipt.isReturn ? 'neutral' : receipt.someBack ? 'wait' : 'good'}>${receiptWords(receipt)}<//>`;
const columns = [
  numberColumn('Delivery'), { key: 'status', title: 'Status', value: receiptWords, render: (r) => html`<${ReceiptTag} receipt=${r} />` }, { key: 'supplierName', title: 'Supplier' }, { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'total', title: 'Total', type: 'money', total: true },
  { key: 'SupplierInvoice', title: 'Their number' }, { key: 'orderNumber', title: 'Order', desk: true }, { key: 'place', title: 'Place', desk: true },
];

export function Receipts({ store, navigate, ctx }) {
  const [range, setRange] = useDays(ctx);
  const [kind, setKind] = useKept('kind', 'all');
  const read = useLoad(() => (range.from && range.to && range.from <= range.to ? readReceipts(store, range) : { rows: [] }), [store, range.from, range.to]);
  const rows = (read.value?.rows ?? []).filter((r) => kind === 'all' || r.isReturn === (kind === 'back'));
  return html`<${Page} title="Deliveries" sub="What came in, and what was sent back" main=${store.can('create', 'receipt') && html`<${Button} main icon="plus" hotkey="F2" onClick=${() => navigate('inventory-receive')}>Receive a delivery<//>`}>
    <${DateRange} label="Days" value=${range} onValue=${setRange} />
    <${Choice} label="Show" hideLabel value=${kind} onValue=${setKind} options=${[{ value: 'all', label: 'All' }, { value: 'in', label: 'Received' }, { value: 'back', label: 'Sent back' }]} />
    <${Loading} of=${read}>${() => html`<${Stack}><${List} file=${`deliveries-${range.from}-to-${range.to}`} caption="Deliveries" columns=${columns} rows=${rows} sort="-Number" onOpen=${(r) => navigate('inventory-receipt', { id: r.id })}
      empty=${{ title: 'No deliveries on these days', body: 'Choose other days, or receive a delivery.' }} /><//>`}<//>
  <//>`;
}
