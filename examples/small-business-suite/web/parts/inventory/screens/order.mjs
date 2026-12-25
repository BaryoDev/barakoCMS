import { html, Button, DataTable, Facts, Loading, Notice, Panel, SheetRows, SheetTable, Stack, money, qty, showDate, sum, useAction, useConfirm, useLoad, useState } from '../../../shell/kit.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { approver } from './together.mjs';
import { approveOrder, cancelOrder, closeOrder } from '../commands.mjs';
import { OrderTag, Page, nameIn, orderStatus, plural, NO_NUMBER, named, numberColumn, theOne, TheOne } from './common.mjs';
import { readOrder } from './data.mjs';
import { NewOrder } from './order-form.mjs';

export const Order = (props) => (props.params.id ? html`<${OneOrder} ...${props} />` : html`<${NewOrder} ...${props} />`);

const amount = { key: 'LineTotal', title: 'Amount', type: 'money', total: true };
const costOf = { key: 'UnitCost', title: 'Cost each', type: 'money' };
const lineColumns = (order) => [
  { key: 'name', title: 'Item', wrap: true, sort: false }, { key: 'Unit', title: 'Unit', sort: false }, { key: 'Qty', title: 'Ordered', type: 'qty', sort: false },
  ...(['Approved', 'Closed'].includes(order.state) ? [{ key: 'received', title: 'Received', type: 'qty', sort: false }, { key: 'left', title: order.state === 'Closed' ? 'Did not come' : 'Still to come', type: 'qty', sort: false }] : []), { ...costOf, sort: false }, { ...amount, sort: false },
];

function OneOrder({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readOrder(store, params.id), [store, params.id]);
  const [printing, setPrinting] = useState(false);
  const { busy, go } = useAction();
  const ask = useConfirm();
  const { order, lists, receipts } = read.value ?? {};
  const back = html`<${Button} icon="left" onClick=${() => navigate('inventory-orders')}>All orders<//>`;
  if (read.value === null && !read.loading && !read.error) return html`<${Page} title="Order" more=${back}><${Notice} tone="wait" title="This order is not here">It may belong to another business.<//><//>`;
  if (!order) return html`<${Page} title="Order" more=${back}><${Loading} of=${read}>${() => null}<//><//>`;

  const may = (name) => store.can('transition', 'purchaseOrder', name);
  const came = order.lines.some((line) => line.received > 0);
  const end = async (command, title, body, label, done) => {
    const yes = await ask({ title, body, confirmLabel: label, danger: true, reason: 'Why?' });
    if (yes) await go(() => run(command, { order: order.id, reason: yes.reason }, { saved: done }));
  };
  const cancel = () => end(cancelOrder, `Cancel ${theOne('order', order.Number)}?`, 'Nothing was received. It stays in the list as cancelled.', 'Cancel the order', `${TheOne('Order', order.Number)} is cancelled`);
  const close = () => end(closeOrder, `Close ${theOne('order', order.Number)}?`, 'What was received stays. What has not come is no longer expected.', 'Close the order', `${TheOne('Order', order.Number)} is closed`);
  const approve = () => go(async () => run(approveOrder, { order: order.id, approvedBy: approver(await staffOf(store, ctx), ctx) }, { saved: { title: `${TheOne('Order', order.Number)} is approved`, detail: 'It can now be sent and received. To stop it, cancel it before anything comes.' } }));
  const copy = () => navigate('inventory-order', { copy: { from: order.Number, supplier: order.Supplier, place: order.Location, terms: order.TermsDays, note: order.Note, boughtFor: order.BoughtFor, lines: order.lines.map((line) => ({ item: line.Item, unit: line.Unit, qty: line.Qty, cost: line.UnitCost })) } }, { once: true });
  const main = order.state === 'Draft' && may('Approve') ? html`<${Button} main icon="check" busy=${busy} onClick=${approve}>Approve the order<//>`
    : order.state === 'Approved' && store.can('create', 'receipt') && html`<${Button} main icon="stock" hotkey="F2" onClick=${() => navigate('inventory-receive', { id: order.id })}>Receive a delivery<//>`;
  const more = html`${back}<${Button} icon="print" onClick=${() => setPrinting(true)}>Print<//>
    ${store.can('create', 'purchaseOrder') && html`<${Button} icon="copy" onClick=${copy}>Copy to a new order<//>`}
    ${order.state === 'Draft' && may('Cancel') && html`<${Button} danger busy=${busy} onClick=${cancel}>Cancel the order<//>`}
    ${order.state === 'Approved' && !came && may('Withdraw') && html`<${Button} danger busy=${busy} onClick=${cancel}>Cancel the order<//>`}
    ${order.state === 'Approved' && came && may('Close') && html`<${Button} busy=${busy} onClick=${close}>Close the order<//>`}`;
  return html`<${Page} title=${named('Order', order.Number)} sub=${html`${order.supplierName} <${OrderTag} order=${order} />`} main=${main} more=${more}>
    <${Stack}>
      ${order.state === 'Draft' && !may('Approve') && html`<${Notice} tone="wait" title="It waits for approval">The owner or a supervisor opens it and presses Approve. Then goods can be received.<//>`}
      ${orderStatus(order) === 'Part' && html`<${Notice} tone="info" title=${`${plural(order.lines.filter((line) => line.left > 0).length, 'item')} still to come`}>Receive the next delivery on this same order. If the rest will not come, close the order.<//>`}
      ${order.EndReason && ['Closed', 'Cancelled'].includes(orderStatus(order)) && html`<${Notice} tone="info" title=${order.state === 'Cancelled' ? 'Why it was cancelled' : 'Why it was closed'}>${order.EndReason}<//>`}
      <${Facts} items=${[['Ordered on', showDate(order.OrderDate)], ['Deliver to', order.place], ['Expected on', showDate(order.ExpectedOn) || 'Not set'], ['Days to pay', order.TermsDays ? plural(order.TermsDays, 'day') : 'On delivery'], ['Ordered by', nameIn(lists.staff, order.OrderedBy) || '-'], ['Approved by', nameIn(lists.staff, order.ApprovedBy) || '-'], order.BoughtFor && ['For', order.BoughtFor]]} />
      ${order.Note && html`<${Notice} title="Note for the supplier">${order.Note}<//>`}
      <${Panel} title="Items"><${DataTable} caption="Items of the order" columns=${lineColumns(order)} rows=${order.lines} /><//>
      ${['Approved', 'Closed'].includes(order.state) && html`<${Panel} title="Deliveries"><${DataTable} caption="Deliveries of this order" rows=${receipts} onOpen=${(r) => navigate('inventory-receipt', { id: r.id })} empty=${{ title: 'Nothing was received yet', body: 'Each delivery is listed here, and what is still to come goes down.' }}
        columns=${[numberColumn('Delivery'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'SupplierInvoice', title: 'Their number' }, { key: 'receivedBy', title: 'Received by' }, { key: 'total', title: 'Total', type: 'money', total: true }]} /><//>`}
    <//>
    ${printing && html`<${OrderPrint} ...${{ store, ctx, order, lists }} onClose=${() => setPrinting(false)} />`}
  <//>`;
}

export const Signatures = ({ who }) => html`<div style=${{ display: 'grid', gridTemplateColumns: `repeat(${who.length}, 1fr)`, gap: '10mm', marginTop: '14mm' }}>${who.map(([label, name]) => html`<div key=${label} style=${{ borderTop: '1px solid currentColor', paddingTop: '2mm' }}>${name && html`<strong>${name}</strong>`}<div>${label}</div></div>`)}</div>`;

function OrderPrint({ store, ctx, order, lists, onClose }) {
  const supplier = lists.suppliers.find((s) => s.id === order.Supplier) ?? {};
  const place = lists.places.find((p) => p.id === order.Location) ?? {};
  const rows = order.lines.map((line) => ({ ...line, code: line.item?.Code ?? '' }));
  const columns = [{ key: 'code', title: 'Code', nowrap: true }, { key: 'name', title: 'Item' }, { key: 'Unit', title: 'Unit' }, { key: 'Qty', title: 'Quantity', value: (line) => qty(line.Qty), type: 'qty' }, costOf, amount];
  return html`<${ReportPrint} name="purchase-order" store=${store} ctx=${ctx} title=${order.state === 'Draft' ? 'Purchase order, not approved yet' : order.state === 'Cancelled' ? 'Purchase order, cancelled' : 'Purchase order'} number=${order.Number || NO_NUMBER} onClose=${onClose}>${() => html`<${Stack}>
    <${SheetRows} rows=${[['Order date', showDate(order.OrderDate)], ['Supplier', supplier.Name], supplier.Contact && ['Contact', [supplier.Contact, supplier.Phone].filter(Boolean).join(', ')], supplier.Address && ['Address', supplier.Address], ['Deliver to', [order.place, place.Address].filter(Boolean).join(', ')],
      ['Expected on', showDate(order.ExpectedOn) || 'As soon as you can'], ['Terms', order.TermsDays ? `${order.TermsDays} days` : 'On delivery'], order.BoughtFor && ['For', order.BoughtFor], order.Note && ['Instructions', order.Note]]} />
    <${SheetTable} columns=${columns} rows=${rows} totals=${false} /><${SheetRows} rows=${[['Total, VAT included', money(sum(rows.map((line) => line.LineTotal)), { currency: true }), 'strong']]} />
    <${Signatures} who=${[['Prepared by', nameIn(lists.staff, order.OrderedBy)], ['Approved by', nameIn(lists.staff, order.ApprovedBy)]]} />
  <//>`}<//>`;
}
