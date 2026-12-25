import { html, Button, DataTable, Dialog, Facts, Form, Loading, Notice, Panel, QuantityInput, SheetRows, SheetTable, Stack, TextInput, dec, money, qty, showDate, sum, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { returnToSupplier } from '../commands.mjs';
import { Page, above, linesText, runNumbered, NO_NUMBER, named, numberColumn } from './common.mjs';
import { readReceipts } from './data.mjs';
import { LineList, Wide, toNextBox } from './lines.mjs';
import { ReceiptTag } from './receipts.mjs';
import { Signatures } from './order.mjs';

async function readReceipt(store, id) {
  const { rows } = await readReceipts(store);
  const receipt = rows.find((row) => row.id === id);
  if (!receipt) return null;
  const mine = new Set(receipt.lines.map((line) => line.id));
  const ordered = receipt.Order ? new Map((await store.list('purchaseLine', { where: { Order: receipt.Order } })).map((line) => [line.id, line.data.Qty])) : new Map();
  return { receipt: { ...receipt, lines: receipt.lines.map((line) => ({ ...line, ordered: ordered.get(line.OrderLine) ?? null })) }, backs: rows.filter((row) => row.isReturn && row.lines.some((line) => mine.has(line.ReturnOf))) };
}

const shown = (receipt) => (receipt.isReturn ? { ...receipt, total: dec(receipt.total).neg(), lines: receipt.lines.map((line) => ({ ...line, Qty: dec(line.Qty).neg(), LineTotal: dec(line.LineTotal).neg() })) } : receipt);

export function Receipt({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readReceipt(store, params.id), [store, params.id]);
  const [open, setOpen] = useState('');
  const back = html`<${Button} icon="left" onClick=${() => navigate('inventory-receipts')}>All deliveries<//>`;
  if (!read.value) return html`<${Page} title="Delivery" more=${back}>${read.loading || read.error ? html`<${Loading} of=${read}>${() => null}<//>` : html`<${Notice} tone="wait" title="This delivery is not here">It may belong to another business.<//>`}<//>`;
  const { backs } = read.value;
  const receipt = shown(read.value.receipt);
  const canReturn = !receipt.isReturn && store.can('create', 'receipt') && receipt.lines.some((line) => above(line.canGoBack));
  // On a return these are the centavos that the rounded cost of one leaves over.
  const cut = (line) => !receipt.isReturn && above(line.AmountOff);
  const columns = [
    { key: 'name', title: 'Item', wrap: true, sort: false }, { key: 'Unit', title: 'Unit', sort: false }, { key: 'ordered', title: 'Ordered', type: 'qty', sort: false }, { key: 'Qty', title: receipt.isReturn ? 'Sent back' : 'Received', type: 'qty', sort: false }, ...(receipt.someBack ? [{ key: 'back', title: 'Sent back since', type: 'qty', sort: false }] : []),
    { key: 'UnitCost', title: 'Cost each', type: 'money', sort: false }, ...(receipt.lines.some(cut) ? [{ key: 'AmountOff', title: 'Taken off', type: 'money', sort: false }] : []), { key: 'LineTotal', title: 'Amount', type: 'money', total: true, sort: false },
  ];
  return html`<${Page} title=${receipt.isReturn ? `Sent back ${receipt.Number || '(number follows)'}` : named('Delivery', receipt.Number)} sub=${html`${receipt.supplierName} <${ReceiptTag} receipt=${receipt} />`}
    more=${html`${back}<${Button} icon="print" onClick=${() => setOpen('print')}>Print<//>${receipt.Order && html`<${Button} onClick=${() => navigate('inventory-order', { id: receipt.Order })}>Open order ${receipt.orderNumber}<//>`}${canReturn && html`<${Button} icon="undo" onClick=${() => setOpen('back')}>Send back or correct<//>`}`}>
    <${Stack}>
      <${Facts} items=${[['Day', showDate(receipt.BusinessDate)], ['Their number', receipt.SupplierInvoice || 'Not written'], ['Place', receipt.place], !receipt.isReturn && ['To be paid by', showDate(receipt.DueDate)], ['Entered by', receipt.receivedBy || '-'], receipt.Note && [receipt.isReturn ? 'Why' : 'Note', receipt.Note]]} />
      <${Panel} title="Items"><${DataTable} caption="Items of the delivery" columns=${columns} rows=${receipt.lines} /><//>
      ${backs.length > 0 && html`<${Panel} title="Sent back from this delivery"><${DataTable} caption="Sent back" rows=${backs.map(shown)} onOpen=${(r) => navigate('inventory-receipt', { id: r.id })} columns=${[numberColumn('Paper'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'Note', title: 'Why', wrap: true }, { key: 'total', title: 'Total', type: 'money', total: true }]} /><//>`}
    <//>
    ${open === 'print' && html`<${ReceiptPrint} ...${{ store, ctx, receipt }} onClose=${() => setOpen('')} />`}
    ${open === 'back' && html`<${SendBack} ...${{ store, ctx, run, navigate, receipt }} onClose=${() => setOpen('')} />`}
  <//>`;
}

function SendBack({ store, ctx, run, navigate, receipt, onClose }) {
  const lines = receipt.lines.filter((line) => above(line.canGoBack));
  const form = useForm({
    initial: { reason: '' },
    check: (v) => ({ reason: !v.reason.trim() && 'Write why, for example: two bottles were broken.', lines: !lines.some((line) => above(v[`back-${line.id}`] || 0)) && 'Type how many go back.' }),
    submit: async (v) => {
      const chosen = lines.filter((line) => above(v[`back-${line.id}`] || 0)).map((line) => ({ line: line.id, qty: v[`back-${line.id}`] }));
      const done = await runNumbered({ run, store }, returnToSupplier, { receipt: receipt.id, reason: v.reason.trim(), staff: (await staffOf(store, ctx))?.id, lines: chosen }, (number, r) => ({
        title: `${linesText(chosen.length)} sent back${number && `, ${number}`}`, detail: `${receipt.supplierName} is owed ${money(r.result.total, { currency: true })} less, and stock is down. If this was a mistake, receive the goods again.`,
      }));
      onClose();
      navigate('inventory-receipt', { id: done.result.id });
    },
  });
  const columns = [{ key: 'left', title: 'Can go back', render: (line) => `${qty(line.canGoBack)} ${line.Unit}` },
    { key: 'back', title: 'Goes back', box: true, width: 170, phone: 'half', render: (line) => html`<${QuantityInput} label=${`Goes back: ${line.name}`} hideLabel max=${line.canGoBack} onEnter=${toNextBox} ...${form.field(`back-${line.id}`)} />` }];
  return html`<${Dialog} open size="large" title="Send goods back" onClose=${onClose}><${Wide}><${Form} form=${form} submitLabel="Take them out of stock" onCancel=${onClose}><${Stack}>
    <p>Use this for goods the supplier takes back, and also to put a wrong delivery right. What you owe goes down by what they cost.</p>
    <${LineList} title="Goods to send back" rows=${lines} columns=${columns} name=${(line) => line.name} sub=${(line) => `${money(line.UnitCost)} each`} />
    ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
    <${TextInput} label="Why?" required ...${form.field('reason')} />
  <//><//><//><//>`;
}

function ReceiptPrint({ store, ctx, receipt, onClose }) {
  const columns = [{ key: 'code', title: 'Code' }, { key: 'name', title: 'Item' }, { key: 'Unit', title: 'Unit' }, { key: 'ordered', title: 'Ordered', type: 'qty' }, { key: 'Qty', title: receipt.isReturn ? 'Sent back' : 'Received', type: 'qty' }, { key: 'UnitCost', title: 'Cost', type: 'money' }, { key: 'LineTotal', title: 'Amount', type: 'money' }];
  return html`<${ReportPrint} name="receiving-report" store=${store} ctx=${ctx} title=${receipt.isReturn ? 'Goods sent back' : 'Receiving report'} number=${receipt.Number || NO_NUMBER} onClose=${onClose}>${() => html`<${Stack}>
    <${SheetRows} rows=${[[receipt.isReturn ? 'Sent back on' : 'Received on', showDate(receipt.BusinessDate)], ['Supplier', receipt.supplierName], receipt.orderNumber && ['Order', receipt.orderNumber], receipt.SupplierInvoice && ['Their number', receipt.SupplierInvoice], ['Place', receipt.place], receipt.Note && ['Note', receipt.Note]]} />
    <${SheetTable} columns=${receipt.isReturn ? columns.filter((c) => c.key !== 'ordered') : columns} rows=${receipt.lines} totals=${false} /><${SheetRows} rows=${[['Total', money(sum(receipt.lines.map((line) => line.LineTotal)), { currency: true }), 'strong']]} />
    <${Signatures} who=${[[receipt.isReturn ? 'Sent by' : 'Received by', receipt.receivedBy], ['Checked by', '']]} />
  <//>`}<//>`;
}
