import { html, Button, Loading, Stack, Tabs, useLoad, useKept } from '../../../shell/kit.mjs';
import { OrderTag, Page, orderWords, numberColumn } from './common.mjs';
import { readOrders } from './data.mjs';
import { List } from './list.mjs';

const TABS = { open: ['Draft', 'Approved'], done: ['Closed', 'Cancelled'] };
const FINISHED_SHOWN = 100;
const columns = (rows) => [
  numberColumn('Order'), { key: 'status', title: 'Status', value: orderWords, render: (r) => html`<${OrderTag} order=${r} />` }, { key: 'supplierName', title: 'Supplier' }, { key: 'OrderDate', title: 'Day', type: 'date', desk: true }, { key: 'ExpectedOn', title: 'Expected', type: 'date' },
  { key: 'total', title: 'Total', type: 'money', total: true }, { key: 'received', title: 'Received', type: 'money', total: true }, { key: 'place', title: 'Deliver to', desk: true }, { key: 'TermsDays', title: 'Days to pay', type: 'number', desk: true },
  ...(rows.some((r) => r.BoughtFor) ? [{ key: 'BoughtFor', title: 'For', wrap: true }] : []),
];

export function Orders({ store, ctx, navigate }) {
  const [tab, setTab] = useKept('tab', 'open');
  const read = useLoad(() => readOrders(store, TABS[tab], tab === 'done' ? { newest: FINISHED_SHOWN } : {}), [store, tab]);
  const waiting = read.value?.rows.filter((r) => r.state === 'Draft').length ?? 0;
  const mayOrder = store.can('create', 'purchaseOrder');
  return html`<${Page} title="Purchase orders" sub=${waiting > 0 ? `${waiting} ${waiting === 1 ? 'waits' : 'wait'} for approval` : 'What was ordered from suppliers'}
    main=${mayOrder && html`<${Button} main icon="plus" hotkey="F2" onClick=${() => navigate('inventory-order')}>New order<//>`}
    more=${mayOrder && html`<${Button} onClick=${() => navigate('inventory-reorder')}>What to buy<//>`}>
    <${Tabs} label="Orders" value=${tab} onValue=${setTab} tabs=${[{ id: 'open', title: 'Open' }, { id: 'done', title: 'Finished' }]}>
      <${Loading} of=${read}>${() => html`<${Stack}><${List} key=${tab} file=${`purchase-orders-${tab}-${ctx.businessDate}`} caption="Purchase orders" columns=${columns(read.value.rows)} rows=${read.value.rows} capped=${read.value.capped && 'For older ones open the supplier.'} sort="-Number" onOpen=${(r) => navigate('inventory-order', { id: r.id })}
        empty=${tab === 'open' ? { title: 'Nothing is on order', body: 'Start from What to buy, or make a new order.' } : { title: 'No finished orders yet', body: 'An order is finished when everything came, or when it is closed.' }} /><//>`}<//>
    <//>
  <//>`;
}
