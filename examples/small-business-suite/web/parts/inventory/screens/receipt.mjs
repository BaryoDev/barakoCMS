import { html, Button, CsvExport, DataTable, Dialog, Facts, Form, Loading, Notice, Panel, QuantityInput, SheetRows, Stack, TextInput, dec, money, qty, showDate, sum, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { returnToSupplier } from '../commands.mjs';
import { listAll } from '../commands/common.mjs';
import { Page, above, linesText, runNumbered, NO_NUMBER, named, numberColumn } from './common.mjs';
import { readReceiptWithBacks } from './data.mjs';
import { LineList, Wide, toNextBox } from './lines.mjs';
import { PriceDialog } from './price-dialog.mjs';
import { costsToCompare } from '../item-costs.mjs';
import { newCosts } from './new-costs.mjs';
import { ReceiptTag } from './receipts.mjs';
import { Signatures } from './order.mjs';

async function readReceipt(store, id) {
  const read = await readReceiptWithBacks(store, id);
  if (!read) return null;
  const { receipt, backs } = read;
  const units = await listAll(store, 'itemUnit');
  const ordered = receipt.Order ? new Map((await store.list('purchaseLine', { where: { Order: receipt.Order } })).map((line) => [line.id, line.data.Qty])) : new Map();
  return { receipt: { ...receipt, lines: receipt.lines.map((line) => ({ ...line, ordered: ordered.get(line.OrderLine) ?? null })) }, backs, units: units.filter((unit) => !unit.Inactive), costs: receipt.isReturn ? [] : newCosts(receipt, await costsToCompare(store, receipt)) };
}

/** The columns only a delivery with lot numbers or expiry dates has. */
const lotColumns = (receipt) => [receipt.lines.some((line) => line.Lot) && { key: 'Lot', title: 'Lot', sort: false }, receipt.lines.some((line) => line.ExpiresOn) && { key: 'ExpiresOn', title: 'Expires on', type: 'date', sort: false }].filter(Boolean);
const lotText = (line) => [line.Lot && `lot ${line.Lot}`, line.ExpiresOn && `expires ${showDate(line.ExpiresOn)}`].filter(Boolean).join(', ');

const shown = (receipt) => (receipt.isReturn ? { ...receipt, total: dec(receipt.total).neg(), lines: receipt.lines.map((line) => ({ ...line, Qty: dec(line.Qty).neg(), LineTotal: dec(line.LineTotal).neg() })) } : receipt);

const percentOf = (key) => (r) => (r[key] === null ? '' : `${qty(r[key])}%`);
const costColumns = [
  { key: 'name', title: 'Item', wrap: true }, { key: 'costBefore', title: 'Cost before', type: 'money' }, { key: 'cost', title: 'Cost now', type: 'money' }, { key: 'price', title: 'Price', type: 'money' },
  { key: 'markupBefore', title: 'Mark-up before', value: percentOf('markupBefore') }, { key: 'markup', title: 'Mark-up now', value: percentOf('markup') }, { key: 'otherPrice', title: 'Price to keep it', type: 'money' },
];

export function Receipt({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readReceipt(store, params.id), [store, params.id]);
  const [open, setOpen] = useState('');
  const [pricing, setPricing] = useState(null);
  const back = html`<${Button} icon="left" onClick=${() => navigate('inventory-receipts')}>All deliveries<//>`;
  if (!read.value) return html`<${Page} title="Delivery" more=${back}>${read.loading || read.error ? html`<${Loading} of=${read}>${() => null}<//>` : html`<${Notice} tone="wait" title="This delivery is not here">It may belong to another business.<//>`}<//>`;
  const { backs, costs, units } = read.value;
  const receipt = shown(read.value.receipt);
  const mixed = costs.filter((row) => row.isMixed);
  const canReturn = !receipt.isReturn && store.can('create', 'receipt') && receipt.lines.some((line) => above(line.canGoBack));
  // On a return these are the centavos that the rounded cost of one leaves over.
  const cut = (line) => !receipt.isReturn && above(line.AmountOff);
  const columns = [
    { key: 'name', title: 'Item', wrap: true, sort: false }, { key: 'Unit', title: 'Unit', sort: false }, ...lotColumns(receipt), { key: 'ordered', title: 'Ordered', type: 'qty', sort: false }, { key: 'Qty', title: receipt.isReturn ? 'Sent back' : 'Received', type: 'qty', sort: false }, ...(receipt.someBack ? [{ key: 'back', title: 'Sent back since', type: 'qty', sort: false }] : []),
    { key: 'UnitCost', title: 'Cost each', type: 'money', sort: false }, ...(receipt.lines.some(cut) ? [{ key: 'AmountOff', title: 'Taken off', type: 'money', sort: false }] : []), { key: 'LineTotal', title: 'Amount', type: 'money', total: true, sort: false },
  ];
  const maySetPrice = store.can('create', 'itemPrice') || store.can('create', 'priceSuggestion');
  return html`<${Page} title=${receipt.isReturn ? `Sent back ${receipt.Number || '(number follows)'}` : named('Delivery', receipt.Number)} sub=${html`${receipt.supplierName} <${ReceiptTag} receipt=${receipt} />`}
    more=${html`${back}<${Button} icon="print" onClick=${() => setOpen('print')}>Print<//>${receipt.Order && html`<${Button} onClick=${() => navigate('inventory-order', { id: receipt.Order })}>Open order ${receipt.orderNumber}<//>`}${canReturn && html`<${Button} icon="undo" onClick=${() => setOpen('back')}>Send back or correct<//>`}`}>
    <${Stack}>
      <${Facts} items=${[['Day', showDate(receipt.BusinessDate)], ['Their number', receipt.SupplierInvoice || 'Not written'], ['Place', receipt.place], !receipt.isReturn && ['To be paid by', showDate(receipt.DueDate)], ['Entered by', receipt.receivedBy || '-'], receipt.lines.some((line) => !line.PriceIncludesVat && above(line.VatRate)) && ['VAT', 'Added to the costs, and in the amounts'], receipt.BoughtFor && ['For', receipt.BoughtFor], receipt.Note && [receipt.isReturn ? 'Why' : 'Note', receipt.Note]]} />
      <${Panel} title="Items" action=${html`<${CsvExport} name=${`delivery-${receipt.Number || receipt.BusinessDate}`} columns=${[{ key: 'code', title: 'Code' }, ...columns]} rows=${receipt.lines} />`}><${DataTable} caption="Items of the delivery" columns=${columns} rows=${receipt.lines} /><//>
      ${costs.length > 0 && maySetPrice && html`<${Panel} title="These came at another cost"><${Stack}><p>Their prices did not change. Open one to see the price that keeps the mark-up it had, and decide.</p>
        ${mixed.length > 0 && html`<p class="hint">${mixed.map((row) => row.name).join(', ')}: one supplier charges VAT and the other does not, so the mark-ups compare what it costs without VAT.</p>`}
        <${DataTable} caption="Goods that came at another cost" rows=${costs} onOpen=${setPricing} openLabel="Look at the price of" columns=${costColumns} /><//><//>`}
      ${backs.length > 0 && html`<${Panel} title="Sent back from this delivery"><${DataTable} caption="Sent back" rows=${backs.map(shown)} onOpen=${(r) => navigate('inventory-receipt', { id: r.id })} columns=${[numberColumn('Paper'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'Note', title: 'Why', wrap: true }, { key: 'total', title: 'Total', type: 'money', total: true }]} /><//>`}
    <//>
    ${pricing && html`<${PriceDialog} ...${{ store, ctx, run, units, item: pricing.item, cost: pricing.cost, ...(pricing.isMixed ? { price: pricing.otherPrice } : { markup: pricing.markupBefore ?? '' }) }} onSaved=${read.reload} onClose=${() => setPricing(null)} />`}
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
    { key: 'back', title: 'Goes back', box: true, width: 170, phone: 'half', render: (line) => html`<${QuantityInput} label=${`Goes back: ${[line.name, line.Lot && `lot ${line.Lot}`].filter(Boolean).join(', ')}`} hideLabel max=${line.canGoBack} onEnter=${toNextBox} ...${form.field(`back-${line.id}`)} />` }];
  return html`<${Dialog} open size="large" title="Send goods back" onClose=${onClose}><${Wide}><${Form} form=${form} submitLabel="Take them out of stock" onCancel=${onClose}><${Stack}>
    <p>Use this for goods the supplier takes back, and also to put a wrong delivery right. What you owe goes down by what they cost.</p>
    <${LineList} title="Goods to send back" rows=${lines} columns=${columns} name=${(line) => line.name} sub=${(line) => [`${money(line.UnitCost)} each`, lotText(line)].filter(Boolean).join(', ')} />
    ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
    <${TextInput} label="Why?" required ...${form.field('reason')} />
  <//><//><//><//>`;
}

function ReceiptPrint({ store, ctx, receipt, onClose }) {
  const columns = [{ key: 'code', title: 'Code', nowrap: true }, { key: 'name', title: 'Item' }, { key: 'Unit', title: 'Unit' }, ...lotColumns(receipt), { key: 'ordered', title: 'Ordered', type: 'qty' }, { key: 'Qty', title: receipt.isReturn ? 'Sent back' : 'Received', type: 'qty' }, { key: 'UnitCost', title: 'Cost', type: 'money' }, { key: 'LineTotal', title: 'Amount', type: 'money' }];
  return html`<${ReportPrint} name="receiving-report" store=${store} ctx=${ctx} title=${receipt.isReturn ? 'Goods sent back' : 'Receiving report'} number=${receipt.Number || NO_NUMBER} onClose=${onClose}>${() => html`<${Stack}>
    <${SheetRows} rows=${[[receipt.isReturn ? 'Sent back on' : 'Received on', showDate(receipt.BusinessDate)], ['Supplier', receipt.supplierName], receipt.orderNumber && ['Order', receipt.orderNumber], receipt.BoughtFor && ['For', receipt.BoughtFor], receipt.SupplierInvoice && ['Their number', receipt.SupplierInvoice], ['Place', receipt.place], receipt.Note && ['Note', receipt.Note]]} />
    <${PaperTable} columns=${receipt.isReturn ? columns.filter((c) => c.key !== 'ordered') : columns} rows=${receipt.lines} totals=${false} /><${SheetRows} rows=${[['Total', money(sum(receipt.lines.map((line) => line.LineTotal)), { currency: true }), 'strong']]} />
    <${Signatures} who=${[[receipt.isReturn ? 'Sent by' : 'Received by', receipt.receivedBy], ['Checked by', '']]} />
  <//>`}<//>`;
}
