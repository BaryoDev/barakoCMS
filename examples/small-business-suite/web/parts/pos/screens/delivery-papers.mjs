// The two full-page papers of a sale the shop delivers.
import { html, Button, Checkbox, Dialog, Loading, SheetRows, Stack, TextInput, dec, money, qty, showDate, useLoad, useState } from '../../../shell/kit.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { Signatures } from '../../hotel/screens/signatures.mjs';
import { deliveryPapers } from '../reports.mjs';
import { vatRows } from './common.mjs';

const lessOf = (line) => dec(line.discount || 0).add(dec(line.lessVat || 0));
const GOODS = [{ key: 'code', title: 'Code' }, { key: 'description', title: 'Item' }, { key: 'unit', title: 'Unit' }, { key: 'qty', title: 'Quantity', type: 'qty' }];
const AMOUNTS = [{ key: 'price', title: 'Price', type: 'money' }, { key: 'less', title: 'Discount', type: 'money', value: (line) => (lessOf(line).isZero() ? '' : lessOf(line)) }, { key: 'total', title: 'Amount', type: 'money' }];

const numberOf = ({ number }) => number ?? 'Number follows when it is sent';
const whereRows = (paper) => [['Customer', paper.customer], ['Deliver to', paper.address], paper.deliverOn && ['Deliver on', showDate(paper.deliverOn)], paper.note && ['Instruction', paper.note]];
const some = (amount) => !dec(amount || 0).isZero();

function sums({ totals, saysVat }) {
  const less = [['Discount by law', totals.statutoryDiscount], ['Discount', totals.otherDiscount], ['VAT taken off', totals.lessVat]].filter(([, amount]) => some(amount));
  return [
    ...less.map(([label, amount]) => [label, money(amount)]), ...vatRows(totals, saysVat).map(([label, amount, look]) => [label, money(amount), look]),
    ['Total', money(totals.total, { currency: true }), 'strong'],
  ];
}

function Paper({ store, ctx, sale, name, title, onClose, children }) {
  const read = useLoad(() => deliveryPapers(store, { sale }), [store, sale]);
  if (!read.value) return html`<${Dialog} open size="small" title=${title} onClose=${onClose}><${Loading} of=${read}>${() => null}<//><//>`;
  return html`<${ReportPrint} store=${store} ctx=${ctx} name=${name} title=${title} number=${numberOf(read.value)} onClose=${onClose}>${() => children(read.value)}<//>`;
}

export function SalesOrderPrint(props) {
  return html`<${Paper} ...${props} name="sales-order" title="Sales order">${(paper) => html`<${Stack}>
    <${SheetRows} rows=${[['Date', showDate(paper.date)], ...whereRows(paper), ['Payment', paper.terms], paper.due && ['To be paid by', showDate(paper.due)]]} />
    <${PaperTable} columns=${[...GOODS, ...AMOUNTS]} rows=${paper.lines} totals=${false} />
    <${SheetRows} rows=${sums(paper)} />
    <${Signatures} names=${[['Prepared by', paper.cashier], ['Approved by', paper.approvedBy], 'Customer']} />
  <//>`}<//>`;
}

/** Amounts are on it only when asked: whoever receives the goods is often not the one who pays. */
export function DeliverySlipPrint(props) {
  const [choice, setChoice] = useState({ vehicle: '', amounts: false, ready: false });
  if (!choice.ready) {
    return html`<${Dialog} open size="small" title="Delivery slip" onClose=${props.onClose} footer=${html`<${Button} onClick=${props.onClose}>Go back<//><${Button} main icon="print" onClick=${() => setChoice({ ...choice, ready: true })}>Show the slip<//>`}><${Stack}>
      <${TextInput} label="Vehicle" hint="Leave it empty to write it by hand." value=${choice.vehicle} onValue=${(vehicle) => setChoice({ ...choice, vehicle })} />
      <${Checkbox} label="Show the amounts" value=${choice.amounts} onValue=${(amounts) => setChoice({ ...choice, amounts })} />
    <//><//>`;
  }
  const line = '____________________';
  return html`<${Paper} ...${props} name="delivery-slip" title="Delivery slip">${(paper) => html`<${Stack}>
    <${SheetRows} rows=${[['Sale of', showDate(paper.date)], ...whereRows(paper)]} />
    <${PaperTable} columns=${choice.amounts ? [...GOODS, ...AMOUNTS] : GOODS} rows=${paper.lines} totals=${false} />
    ${choice.amounts && html`<${SheetRows} rows=${sums(paper)} />`}
    <${SheetRows} rows=${[['Vehicle', choice.vehicle.trim() || line], ['Time out', line], ['Time received', line]]} />
    <${Signatures} names=${['Delivered by', 'Received by']} />
  <//>`}<//>`;
}

export function DeliveryPrint({ which, ...props }) {
  if (which === 'sales-order') return html`<${SalesOrderPrint} ...${props} />`;
  return which === 'delivery-slip' ? html`<${DeliverySlipPrint} ...${props} />` : null;
}

export const DeliveryButtons = ({ onOpen }) => html`<${Button} icon="print" onClick=${() => onOpen('sales-order')}>Sales order<//><${Button} icon="print" onClick=${() => onOpen('delivery-slip')}>Delivery slip<//>`;
