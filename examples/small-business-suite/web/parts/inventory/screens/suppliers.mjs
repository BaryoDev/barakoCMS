import { html, Button, Checkbox, Columns, Dialog, Facts, Form, KeyFigure, KeyFigures, Loading, Notice, QuantityInput, SheetRows, SheetTable, Stack, StatusTag, Tabs, TextInput, money, showDate, sum, useAction, useConfirm, useForm, useLoad, useKept, useState, useToast } from '../../../shell/kit.mjs';
import { useKeeping } from '../../shared/keep-balances.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { saveEntry } from '../../hotel/screens/setup-list.mjs';
import { addSupplier, voidSupplierPayment } from '../commands.mjs';
import { CLOSED_SHIFT, stillIn } from '../../../engine/still-in.mjs';
import { listAll, namedBy } from '../commands/common.mjs';
import { supplierStatement } from '../reports.mjs';
import { METHOD_KINDS, Page, OrderTag, above, below, dueWords, orderWords, plural, NO_NUMBER, numberColumn, theOne, TheOne } from './common.mjs';
import { List, ShortTable } from './list.mjs';
import { readOrders, readReceipts, readSuppliers } from './data.mjs';
import { billColumn, billName, openBill } from './supplier-bills.mjs';
import { PaySupplier } from './supplier-pay.mjs';
import { ReceiptTag, receiptWords } from './receipts.mjs';

const listColumns = (seesMoney) => [
  { key: 'Name', title: 'Supplier', wrap: true }, { key: 'use', title: 'In use', value: (r) => (r.Inactive ? 'No' : 'Yes'), render: (r) => (r.Inactive ? html`<${StatusTag}>Not in use<//>` : 'Yes'), desk: true },
  ...(seesMoney ? [{ key: 'owed', title: 'We owe', type: 'money', total: true }, { key: 'late', title: 'Of that late', type: 'money', total: true }] : []),
  { key: 'toCome', title: 'Goods still to come', type: 'money', total: true }, { key: 'ordered', title: 'Open orders', type: 'money', total: true, desk: true }, { key: 'received', title: 'Of that received', type: 'money', total: true, desk: true }, { key: 'Contact', title: 'Contact', desk: true }, { key: 'Phone', title: 'Phone' },
];

const unnamedWords = ({ owed }) => (below(owed) ? `${money(-owed, { currency: true })} more was paid in the books than is owed without a name` : `${money(owed, { currency: true })} is owed with no supplier named`);

export function Suppliers({ store, ctx, run, navigate }) {
  const read = useLoad(() => readSuppliers(store, ctx), [store, ctx.businessDate]);
  useKeeping(store, ctx, read.value);
  const [adding, setAdding] = useState(false);
  const value = read.value;
  const owing = value && [...value.rows, value.unnamed];
  return html`<${Page} title="Suppliers" sub="Who you buy from, what is still to come, and what you owe" main=${store.can('create', 'supplier') && html`<${Button} main icon="plus" hotkey="F2" onClick=${() => setAdding(true)}>Add a supplier<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${value.seesMoney && html`<${KeyFigures} label="All suppliers"><${KeyFigure} label="We owe" type="money" value=${sum(owing.map((r) => r.owed))} note="For what was received" /><${KeyFigure} label="Of that late" type="money" value=${sum(owing.map((r) => r.late))} tone=${owing.some((r) => above(r.late)) ? 'bad' : undefined} /><${KeyFigure} label="Goods still to come" type="money" value=${sum(value.rows.map((r) => r.toCome))} note="Ordered, not owed yet" /><//>`}
      ${value.unnamed.owed !== 0 && html`<${Notice} tone="wait" title=${unnamedWords(value.unnamed)} action=${html`<${Button} onClick=${() => navigate('construction-unnamed')}>Look at it<//>`}>It is counted in what we owe, but it is on none of the suppliers below.<//>`}
      <${List} file=${`suppliers-${ctx.businessDate}`} caption="Suppliers" columns=${listColumns(value.seesMoney)} rows=${value.rows} sort="Name" onOpen=${(r) => navigate('inventory-supplier', { id: r.id })} empty=${{ title: 'No suppliers yet', body: 'Add the first one, then you can order from it.' }} />
    <//>`}<//>
    ${adding && html`<${SupplierDialog} ...${{ store, ctx, run }} onSaved=${(id) => navigate('inventory-supplier', { id })} onClose=${() => setAdding(false)} />`}
  <//>`;
}

/** Adds a supplier, or changes one. `name` starts a new one that somebody just typed elsewhere. */
export function SupplierDialog({ store, ctx, run, supplier, name = '', onSaved, onClose }) {
  const toast = useToast();
  const s = supplier ?? {};
  const form = useForm({
    draft: supplier || name ? undefined : 'stock-supplier',
    initial: { name: s.Name ?? name, contact: s.Contact ?? '', phone: s.Phone ?? '', email: s.Email ?? '', address: s.Address ?? '', taxId: s.TaxId ?? '', chargesVat: s.ChargesVat ?? false, terms: String(s.TermsDays ?? 0), used: !s.Inactive },
    check: (v) => ({ name: !v.name.trim() && 'Write the name.' }),
    submit: async (v) => {
      const termsDays = Number(v.terms || 0);
      if (supplier) {
        await saveEntry(store, ctx, 'supplier', await store.get(supplier.id), { Name: v.name.trim(), Contact: v.contact.trim(), Phone: v.phone.trim(), Email: v.email.trim(), Address: v.address.trim(), TaxId: v.taxId.trim(), ChargesVat: v.chargesVat, TermsDays: termsDays, Inactive: !v.used });
        toast.good({ title: `${v.name.trim()} is saved`, detail: 'Papers already made keep their dates and amounts.' });
      } else {
        const text = (x) => x.trim() || undefined;
        const done = await run(addSupplier, { name: v.name, contact: text(v.contact), phone: text(v.phone), email: text(v.email), address: text(v.address), taxId: text(v.taxId), chargesVat: v.chargesVat, termsDays }, { saved: { title: `${v.name.trim()} is added`, detail: 'Open it to change anything.' } });
        onSaved?.(done.result.id);
      }
      onClose();
    },
  });
  return html`<${Dialog} open title=${supplier ? 'Change the supplier' : 'Add a supplier'} onClose=${onClose}><${Form} form=${form} submitLabel="Save the supplier" onCancel=${onClose}><${Stack}>
    <${TextInput} label="Name" required ...${form.field('name')} />
    <${Columns} min=${200}><${TextInput} label="Contact person" ...${form.field('contact')} /><${TextInput} label="Phone" type="tel" ...${form.field('phone')} /><${TextInput} label="Email" type="email" ...${form.field('email')} /><${QuantityInput} label="Days to pay" unit="days" places=${0} hint="0 is on delivery" ...${form.field('terms')} /><//>
    <${TextInput} label="Address" multiline ...${form.field('address')} />
    <${TextInput} label="Tax number" ...${form.field('taxId')} />
    <${Checkbox} label="It charges VAT" hint="If your business is registered for VAT, the VAT in its bills is then taken out of what the goods cost you." ...${form.field('chargesVat')} />
    ${supplier && html`<${Checkbox} label="In use" hint="One that is not in use cannot be chosen any more. Its papers stay." ...${form.field('used')} />`}
  <//><//><//>`;
}

async function readSupplier(store, ctx, id) {
  const { rows, seesMoney } = await readSuppliers(store, ctx);
  const supplier = rows.find((r) => r.id === id);
  if (!supplier) return null;
  const [orders, receipts, statement, payments, methods, shifts] = await Promise.all([
    readOrders(store, ['Draft', 'Approved', 'Closed', 'Cancelled'], { supplier: id, newest: 100 }), readReceipts(store, { supplier: id, newest: 100 }), ...(seesMoney ? [supplierStatement(store, { supplier: id }), listAll(store, 'supplierPayment', { where: { Supplier: id } }), listAll(store, 'payMethod'), store.can('read', 'shift') ? stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT }) : []] : []),
  ]);
  const costs = (payments ?? []).map((p) => p.Cost).filter(Boolean);
  const [paidFor, paidCosts] = await Promise.all([namedBy(store, 'receipt', (payments ?? []).map((p) => p.Receipt)), costs.length > 0 ? namedBy(store, 'projectCost', costs) : new Map()]);
  const named = new Map((methods ?? []).map((m) => [m.id, m.Name]));
  const open = new Set((shifts ?? []).map((shift) => shift.id));
  return {
    supplier, seesMoney, orders: orders.rows, receipts: receipts.rows, statement, methods,
    payments: payments?.map((p) => ({ ...p, isOpen: p.state === 'Posted' && (p.Shift ? open.has(p.Shift) : p.BusinessDate === ctx.businessDate), how: named.get(p.Method) ?? METHOD_KINDS[p.MethodKind] ?? p.MethodKind, mark: p.ChequeNumber || p.Reference || '', forBill: paidFor.get(p.Receipt)?.Number ?? paidCosts.get(p.Cost)?.Description ?? '' })), hasOlder: { orders: orders.capped, receipts: receipts.capped },
  };
}

const WHAT = { Receipt: 'Delivery', Return: 'Sent back', Payment: 'Payment' };
const statementColumns = [
  { key: 'date', title: 'Day', type: 'date', sort: false }, { key: 'what', title: 'What', value: (r) => r.detail || (WHAT[r.what] ?? r.what), sort: false }, { ...numberColumn('Number', 'number'), value: (r) => (r.detail ? '' : r.number || NO_NUMBER), sort: false }, { key: 'reference', title: 'Their number', sort: false },
  { key: 'more', title: 'Added', type: 'money', value: (r) => (below(r.amount) ? '' : r.amount), sort: false }, { key: 'less', title: 'Taken off', type: 'money', value: (r) => (below(r.amount) ? -r.amount : ''), sort: false }, { key: 'balance', title: 'We owe', type: 'money', sort: false },
];

export function Supplier({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readSupplier(store, ctx, params.id), [store, params.id, ctx.businessDate]);
  const [dialog, setDialog] = useState(null);
  const [tab, setTab] = useKept('tab', '');
  const back = html`<${Button} icon="left" onClick=${() => navigate('inventory-suppliers')}>All suppliers<//>`;
  if (!read.value) return html`<${Page} title="Supplier" more=${back}>${read.loading || read.error ? html`<${Loading} of=${read}>${() => null}<//>` : html`<${Notice} tone="wait" title="This supplier is not here">It may belong to another business.<//>`}<//>`;
  const { supplier, seesMoney, orders, receipts, statement, payments, methods, hasOlder } = read.value;
  const mayPay = seesMoney && store.can('create', 'supplierPayment');
  const tabs = [...(seesMoney ? [{ id: 'bills', title: 'Bills to pay', count: supplier.bills.length }] : []), { id: 'orders', title: 'Orders', count: orders.length }, { id: 'receipts', title: 'Deliveries', count: receipts.length }, ...(seesMoney ? [{ id: 'payments', title: 'Payments', count: payments.length }, { id: 'statement', title: 'Statement' }] : [])];
  const chosen = tab || tabs[0].id;
  const pay = (bill) => setDialog({ pay: bill ?? 'all' });
  return html`<${Page} title=${supplier.Name} sub=${[supplier.Contact, supplier.Phone].filter(Boolean).join(', ')} main=${mayPay && html`<${Button} main onClick=${() => pay()}>Pay the supplier<//>`}
    more=${html`${back}${store.can('update', 'supplier') && html`<${Button} icon="edit" onClick=${() => setDialog({ edit: true })}>Change<//>`}${store.can('create', 'purchaseOrder') && !supplier.Inactive && html`<${Button} icon="plus" onClick=${() => navigate('inventory-order', { copy: { from: supplier.id, supplier: supplier.id, terms: supplier.TermsDays ?? 0, lines: [] } }, { once: true })}>New order<//>`}`}>
    <${Stack}>
      <${KeyFigures} label="Money and goods">${seesMoney && html`<${KeyFigure} label=${below(supplier.owed) ? 'Paid ahead' : 'We owe'} type="money" value=${below(supplier.owed) ? -supplier.owed : supplier.owed} note="For what was received" /><${KeyFigure} label="Of that late" type="money" value=${supplier.late} tone=${above(supplier.late) ? 'bad' : undefined} />`}<${KeyFigure} label="Goods still to come" type="money" value=${supplier.toCome} note="Ordered, not owed yet" /><//>
      <${Facts} items=${[['Days to pay', supplier.TermsDays ? plural(supplier.TermsDays, 'day') : 'On delivery'], supplier.Email && ['Email', supplier.Email], supplier.Address && ['Address', supplier.Address], supplier.TaxId && ['Tax number', supplier.TaxId], ['VAT', supplier.ChargesVat ? 'It charges VAT' : 'It does not charge VAT'], supplier.Inactive && ['In use', 'No']]} />
      <${Tabs} label="Papers" value=${chosen} onValue=${setTab} tabs=${tabs}>
        ${chosen === 'bills' && html`<${Bills} ...${{ ctx, supplier, mayPay, pay, navigate }} />`}
        ${chosen === 'orders' && html`<${ShortTable} caption="Orders" rows=${orders} capped=${hasOlder.orders} sort="-Number" onOpen=${(r) => navigate('inventory-order', { id: r.id })} empty=${{ title: 'No orders yet', body: 'Orders to this supplier are listed here.' }} columns=${[numberColumn('Order'), { key: 'status', title: 'Status', value: orderWords, render: (r) => html`<${OrderTag} order=${r} />` }, { key: 'OrderDate', title: 'Day', type: 'date' }, { key: 'ExpectedOn', title: 'Expected', type: 'date' }, { key: 'total', title: 'Total', type: 'money' }, { key: 'received', title: 'Received', type: 'money' }]} />`}
        ${chosen === 'receipts' && html`<${ShortTable} caption="Deliveries" rows=${receipts} capped=${hasOlder.receipts && 'For older ones open Deliveries and choose the days.'} sort="-Number" onOpen=${(r) => navigate('inventory-receipt', { id: r.id })} empty=${{ title: 'No deliveries yet', body: 'What comes in from this supplier is listed here.' }} columns=${[numberColumn('Delivery'), { key: 'status', title: 'Status', value: receiptWords, render: (r) => html`<${ReceiptTag} receipt=${r} />` }, { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'SupplierInvoice', title: 'Their number' }, { key: 'total', title: 'Total', type: 'money', total: true }]} />`}
        ${chosen === 'payments' && html`<${Payments} ...${{ store, ctx, run, payments }} />`}
        ${chosen === 'statement' && html`<${Stack}><div class="row"><${Button} icon="print" onClick=${() => setDialog({ print: true })}>Print the statement<//></div><${ShortTable} caption="Statement" columns=${statementColumns} rows=${[...statement.rows].reverse()} empty=${{ title: 'Nothing yet', body: 'Bills and payments are listed here in order.' }} /><//>`}
      <//>
    <//>
    ${dialog?.edit && html`<${SupplierDialog} ...${{ store, ctx, run, supplier }} onClose=${() => setDialog(null)} />`}
    ${dialog?.pay && html`<${PaySupplier} ...${{ store, ctx, run, supplier, methods }} bill=${dialog.pay === 'all' ? null : dialog.pay} onClose=${() => setDialog(null)} />`}
    ${dialog?.print && html`<${ReportPrint} name="supplier-statement" store=${store} ctx=${ctx} title="Supplier statement" onClose=${() => setDialog(null)}>${() => html`<${Stack}><${SheetRows} rows=${[['Supplier', supplier.Name], supplier.Address && ['Address', supplier.Address], ['Up to', showDate(ctx.businessDate)]]} /><${SheetTable} columns=${statementColumns} rows=${statement.rows} /><${SheetRows} rows=${[['We owe', money(statement.closing, { currency: true }), 'strong']]} /><//>`}<//>`}
  <//>`;
}

function Bills({ ctx, supplier, mayPay, pay, navigate }) {
  return html`<${ShortTable} caption="Bills to pay" rows=${supplier.bills} sort="due" onOpen=${openBill(navigate)} empty=${{ title: 'Nothing is owed', body: 'A bill that is not paid yet is listed here.' }}
    columns=${[billColumn, { key: 'due', title: 'Due', render: (r) => (r.due < ctx.businessDate ? html`<${StatusTag} tone="bad">${dueWords(r.due, ctx.businessDate)}<//>` : showDate(r.due)) }, { key: 'balance', title: 'Left to pay', type: 'money', total: true },
      mayPay && { key: 'do', title: 'Pay', sort: false, value: () => '', render: (r) => above(r.balance) && html`<${Button} onClick=${(event) => { event.stopPropagation(); pay(r); }}>Pay this<span class="unseen"> bill ${billName(r)}</span><//>` },
      { key: 'total', title: 'Total', type: 'money', total: true, desk: true }, { key: 'paid', title: 'Paid', type: 'money', total: true }, { key: 'invoice', title: 'Their number' }].filter(Boolean)} />`;
}

function Payments({ store, ctx, run, payments }) {
  const { busy, go } = useAction();
  const ask = useConfirm();
  const undo = async (p) => {
    const yes = await ask({ title: `Void ${theOne('payment', p.Number)}?`, body: `${money(p.Amount, { currency: true })} is owed again. The payment stays in the list as void.`, confirmLabel: 'Void the payment', danger: true, reason: 'Why?' });
    if (!yes) return;
    await go(() => run(voidSupplierPayment, { payment: p.id, reason: yes.reason }, { saved: `${TheOne('Payment', p.Number)} is void` }));
  };
  const may = store.can('transition', 'supplierPayment', 'Void');
  const canUndo = (p) => may && p.isOpen;
  return html`${!may && payments.some((p) => p.isOpen) && html`<p class="hint">Only the owner or a supervisor can void a payment: one from a drawer while its shift is open, any other on the day it was made.</p>`}<${ShortTable} caption="Payments" rows=${payments} sort="-Number" empty=${{ title: 'Nothing was paid yet', body: 'Payments to this supplier are listed here.' }}
    columns=${[numberColumn('Payment'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'state', title: 'Status', value: (p) => (p.state === 'Posted' ? 'Paid' : 'Void'), render: (p) => html`<${StatusTag} tone=${p.state === 'Posted' ? 'good' : 'neutral'}>${p.state === 'Posted' ? 'Paid' : 'Void'}<//>` }, { key: 'how', title: 'Paid by' }, { key: 'mark', title: 'Reference' }, { key: 'forBill', title: 'For the bill' }, { key: 'Note', title: 'Note', value: (p) => p.VoidReason || p.Note || '', wrap: true }, { key: 'Amount', title: 'Amount', type: 'money' },
      payments.some(canUndo) && { key: 'do', title: 'Correct', sort: false, value: () => '', render: (p) => canUndo(p) && html`<${Button} danger busy=${busy} onClick=${() => undo(p)}>Void<//>` }].filter(Boolean)} />`;
}
