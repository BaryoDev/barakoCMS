import { html } from '../../../shell/kit.mjs';
import { ReportScreen } from '../../hotel/screens/report-kit.mjs';
import { payables, purchasesByItem, purchasesBySupplier, valuation } from '../reports.mjs';
import { numberColumn } from './common.mjs';
import { stockMovement } from './data.mjs';

const keyed = (rows, idOf) => rows.map((row) => ({ ...row, id: idOf(row) }));
const money = (key, title) => ({ key, title, type: 'money', total: true });
const count = (key, title) => ({ key, title, type: 'qty' });
const kinds = [{ key: 'category', title: 'Category' }, { key: 'items', title: 'Items', type: 'number', total: true }, money('value', 'Value at cost')];

export function StockValue(props) {
  const load = async (store, { date }) => { const v = await valuation(store, { date }); return { ...v, rows: keyed(v.rows, (r) => `${r.item} ${r.location}`), byCategory: keyed(v.byCategory, (r) => r.category) }; };
  const open = (r) => props.navigate('inventory-item', { id: r.item, location: r.location });
  return html`<${ReportScreen} ...${props} by="day" name="stock-value" title="Value of the stock" intro="What was on the shelves at the end of a day, at average cost" load=${load}
    figures=${(v) => [{ label: 'Value at cost', type: 'money', value: v.total }, { label: 'Items', type: 'number', value: v.rows.length }]}
    tabs=${[{ id: 'items', title: 'By item', count: (v) => v.rows.length, sort: 'name', onOpen: open, openLabel: 'Open the stock card of', columns: () => [{ key: 'name', title: 'Item', wrap: true }, { key: 'place', title: 'Place' }, count('qty', 'On hand'), { key: 'unit', title: 'Unit' }, { key: 'average', title: 'Average cost', type: 'money' }, money('value', 'Value at cost'), { key: 'code', title: 'Code', nowrap: true }], empty: { title: 'No stock on this day', body: 'Choose a later day.' } },
      { id: 'category', title: 'By category', rows: (v) => v.byCategory, columns: () => kinds }]} />`;
}

export function StockMovement(props) {
  const columns = () => [{ key: 'name', title: 'Item', wrap: true }, count('start', 'At the start'), count('bought', 'Bought'), count('sold', 'Sold'), count('other', 'Other changes'), count('end', 'At the end'), { key: 'unit', title: 'Unit' }, money('value', 'Value at the end'), { key: 'code', title: 'Code', nowrap: true }];
  return html`<${ReportScreen} ...${props} name="stock-movement" title="Movement of the stock" intro="What came, what went, and what did not move" load=${stockMovement}
    figures=${(v) => [{ label: 'Items that moved', type: 'number', value: v.moved }, { label: 'Items that did not', type: 'number', value: v.rows.length - v.moved }]}
    tabs=${[{ id: 'moved', title: 'Moved', rows: (v) => v.rows.filter((r) => r.moves > 0), count: (v) => v.moved, columns, sort: '-sold', onOpen: (r) => props.navigate('inventory-item', { id: r.id }) },
      { id: 'still', title: 'Did not move', rows: (v) => v.rows.filter((r) => r.moves === 0), count: (v) => v.rows.length - v.moved, columns: () => columns().filter((c) => ['name', 'end', 'unit', 'value', 'code'].includes(c.key)), sort: '-value', onOpen: (r) => props.navigate('inventory-item', { id: r.id }), empty: { title: 'Every item moved', body: 'Nothing stood still on these days.' } }]} />`;
}

export function Purchases(props) {
  const load = async (store, range) => { const [s, i] = await Promise.all([purchasesBySupplier(store, range), purchasesByItem(store, range)]); return { suppliers: keyed(s.rows, (r) => r.supplier), items: keyed(i.rows, (r) => r.item), total: s.total, capped: s.capped || i.capped }; };
  const sums = [money('received', 'Received'), money('returned', 'Sent back'), money('total', 'Total'), money('inputVat', 'VAT in it'), money('net', 'Without VAT')];
  return html`<${ReportScreen} ...${props} name="purchases" title="Purchases" intro="Deliveries, less what was sent back" load=${load}
    figures=${(v) => [{ label: 'Bought', type: 'money', value: v.total.total }, { label: 'VAT in it', type: 'money', value: v.total.inputVat }, { label: 'Without VAT', type: 'money', value: v.total.net }]}
    tabs=${[{ id: 'supplier', title: 'By supplier', rows: (v) => v.suppliers, count: (v) => v.suppliers.length, sort: '-total', columns: () => [{ key: 'name', title: 'Supplier', wrap: true }, { key: 'deliveries', title: 'Deliveries', type: 'number', total: true }, ...sums], onOpen: (r) => props.navigate('inventory-supplier', { id: r.supplier }) },
      { id: 'item', title: 'By item', rows: (v) => v.items, count: (v) => v.items.length, sort: '-total', columns: () => [{ key: 'name', title: 'Item', wrap: true }, count('qty', 'Quantity'), { key: 'unit', title: 'Unit' }, ...sums, { key: 'code', title: 'Code', nowrap: true }], onOpen: (r) => props.navigate('inventory-item', { id: r.item }) }]} />`;
}

const AGES = [['notDue', 'Not due'], ['days30', '1 to 30 late'], ['days60', '31 to 60 late'], ['days90', '61 to 90 late'], ['over90', 'Over 90 late']];
const ageWords = Object.fromEntries(AGES);

export function Payables(props) {
  const load = async (store, { date }) => { const v = await payables(store, { date }, props.ctx); return { ...v, rows: keyed(v.rows, (r) => r.supplier), bills: v.rows.flatMap((r) => r.bills.map((bill) => ({ ...bill, name: r.name }))) }; };
  return html`<${ReportScreen} ...${props} by="day" name="payables" title="Owed to suppliers" intro="What was received and not paid, by how late it is" load=${load}
    figures=${(v) => [{ label: 'We owe', type: 'money', value: v.totals.total }, ...AGES.map(([key, label]) => ({ label, type: 'money', value: v.totals[key] }))]}
    tabs=${[{ id: 'supplier', title: 'By supplier', count: (v) => v.rows.length, sort: '-total', columns: () => [{ key: 'name', title: 'Supplier', wrap: true }, money('total', 'We owe'), ...AGES.map(([key, label]) => money(key, label))], onOpen: (r) => props.navigate('inventory-supplier', { id: r.supplier }), empty: { title: 'Nothing is owed', body: 'Every delivery is paid.' } },
      { id: 'bill', title: 'By bill', rows: (v) => v.bills, count: (v) => v.bills.length, sort: 'due', columns: () => [{ key: 'name', title: 'Supplier', wrap: true }, numberColumn('Delivery', 'number'), { key: 'invoice', title: 'Their number' }, { key: 'date', title: 'Day', type: 'date' }, { key: 'due', title: 'Due', type: 'date' }, { key: 'age', title: 'How late', value: (r) => ageWords[r.age] }, money('total', 'Total'), money('paid', 'Paid'), money('balance', 'Left to pay')], onOpen: (r) => props.navigate('inventory-receipt', { id: r.id }), empty: { title: 'Nothing is owed', body: 'Every delivery is paid.' } }]} />`;
}
