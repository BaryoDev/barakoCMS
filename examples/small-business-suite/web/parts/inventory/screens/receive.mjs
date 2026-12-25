import { html, Button, Loading, Notice, Stack, useLoad } from '../../../shell/kit.mjs';
import { NoPlaces, OrderTag, Page, dueWords, orderWords, plural, readLists, numberColumn, theOne, TheOne } from './common.mjs';
import { readOrder, readOrders } from './data.mjs';
import { ShortTable } from './list.mjs';
import { ReceiveForm } from './receive-form.mjs';

export function Receive(props) {
  const { params } = props;
  if (params.id) return html`<${FromOrder} ...${props} />`;
  return params.free ? html`<${WithoutOrder} ...${props} />` : html`<${ChooseOrder} ...${props} />`;
}

function ChooseOrder({ store, ctx, navigate }) {
  const read = useLoad(() => readOrders(store, ['Approved']), [store]);
  const free = () => navigate('inventory-receive', { free: true });
  const come = (row) => plural(row.lines.filter((line) => line.left > 0).length, 'item');
  return html`<${Page} title="Receive a delivery" sub="Which order did it come from?" main=${html`<${Button} main=${read.value?.rows.length === 0} onClick=${free}>Receive without an order<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}><${ShortTable} caption="Orders that are still to come" columns=${[{ key: 'supplierName', title: 'Supplier' }, numberColumn('Order'), { key: 'OrderDate', title: 'Ordered on', type: 'date', desk: true }, { key: 'ExpectedOn', title: 'Expected', value: (r) => dueWords(r.ExpectedOn, ctx.businessDate).replace('Due ', '') }, { key: 'come', title: 'Still to come', value: come }, { key: 'status', title: 'Status', value: orderWords, render: (r) => html`<${OrderTag} order=${r} />` }]}
      rows=${read.value.rows} capped=${read.value.capped} openLabel="Receive from" onOpen=${(r) => navigate('inventory-receive', { id: r.id })} empty=${{ title: 'No approved order is waiting', body: 'An order must be approved before it can be received. You can also receive goods that have no order.' }} /><//>`}<//>
  <//>`;
}

function WithoutOrder(props) {
  const read = useLoad(() => readLists(props.store), [props.store]);
  return html`<${Page} title="Receive without an order" sub="Choose the supplier, then add what came"><${Loading} of=${read}>${() => (read.value.places.length === 0 ? html`<${NoPlaces} navigate=${props.navigate} />` : html`<${ReceiveForm} ...${props} lists=${read.value} />`)}<//><//>`;
}

function FromOrder(props) {
  const { store, navigate, params } = props;
  const read = useLoad(() => readOrder(store, params.id), [store, params.id]);
  const order = read.value?.order;
  return html`<${Page} title=${order ? `Receive ${theOne('order', order.Number)}` : 'Receive a delivery'} sub=${order && `From ${order.supplierName}. Count what came and type it. What does not come now stays on the order.`} more=${html`<${Button} icon="left" onClick=${() => navigate('inventory-receive')}>Other orders<//>`}>
    <${Loading} of=${read}>${() => (order?.state === 'Approved' ? html`<${ReceiveForm} ...${props} order=${order} lists=${read.value.lists} />`
      : html`<${Notice} tone="wait" title=${order ? `${TheOne('Order', order.Number)} is not waiting for goods` : 'This order is not here'} action=${order && html`<${Button} onClick=${() => navigate('inventory-order', { id: order.id })}>Open the order<//>`}>Only an approved order that is not finished can be received.<//>`)}<//>
  <//>`;
}
