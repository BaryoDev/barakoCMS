// One sale: what was sold, how it was paid, who did what, and what can still be done with it.
import { html, Button, DataTable, Facts, Loading, Notice, Panel, Row, Screen, Stack, Columns, dec, money, qty, showDate, showTime, sum, useLoad, useState, useToast } from '../../../shell/kit.mjs';
import { run as submit } from '../../../engine/run.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { isMoneyBack, loadSale, methodName, positionOf } from '../commands/money.mjs';
import { discountOf } from '../commands/pricing.mjs';
import { cashierName } from '../reports/sales.mjs';
import { DISCOUNT_KINDS, NO_NUMBER, PAYMENT_KINDS, SaleTag, ShiftNotice, above, customerName, named, theOne, useLists, useTill } from './common.mjs';
import { ApproveDialog, actAs, isManager } from './approve.mjs';
import { CollectDialog } from './collect.mjs';
import { DeliveryButtons, DeliveryPrint } from './delivery-papers.mjs';
import { ReturnDialog } from './sale-return.mjs';
import { voidNoted } from './noted.mjs';
import { SlipPrint, VoidPrint } from './slip.mjs';
import { totalRows } from './sell-parts.mjs';

async function readSale(store, id) {
  const loaded = await loadSale(store, id);
  const [entry, shift, customer, original] = await Promise.all([store.get(id), store.get(loaded.sale.Shift), loaded.sale.Customer ? store.get(loaded.sale.Customer) : null, loaded.sale.ReturnOf ? store.get(loaded.sale.ReturnOf) : null]);
  const day = { from: loaded.sale.BusinessDate, to: loaded.sale.BusinessDate };
  return { ...loaded, saysVat: await saysVat(store, day, loaded.lines), by: entry.createdBy, pending: entry.pending === true, shiftOpen: shift?.state === 'Open', shiftNumber: shift?.data.Number, customer: customer?.data ?? null, original, owed: positionOf(loaded).owed };
}

/** Columns that are empty on every row only take up room, most of all on a phone. */
const filled = (columns, rows, always) => columns.filter((c) => always.includes(c.key) || rows.some((row) => { const x = c.value ? c.value(row) : row[c.key]; return x && !(c.type === 'money' && dec(x).isZero()); }));

const lineColumns = [
  { key: 'Description', title: 'Item', wrap: true }, { key: 'Qty', title: 'Quantity', type: 'qty' }, { key: 'Unit', title: 'Unit' }, { key: 'UnitPrice', title: 'Price', type: 'money' }, { key: 'LineTotal', title: 'Amount', type: 'money', total: true },
  { key: 'less', title: 'Less', type: 'money', value: (l) => dec(l.LessVat || 0).add(discountOf(l)), render: (l) => { const less = dec(l.LessVat || 0).add(discountOf(l)); return less.isZero() ? '' : `${money(less)} ${DISCOUNT_KINDS[l.DiscountKind] ?? ''}`; } },
  { key: 'PriceReason', title: 'Why', wrap: true },
];
const paymentColumns = (methods) => [
  { key: 'Number', title: 'Payment', value: (p) => p.Number ?? 'Not sent yet' }, { key: 'PaidAt', title: 'Time', type: 'datetime' }, { key: 'Kind', title: 'What', value: (p) => PAYMENT_KINDS[p.Kind] ?? p.Kind },
  { key: 'Method', title: 'Paid by', value: (p) => methodName(methods, p) },
  { key: 'Amount', title: 'Amount', type: 'money', value: (p) => (isMoneyBack(p) ? dec(p.Amount).neg() : p.Amount) }, { key: 'Tendered', title: 'Received', type: 'money' }, { key: 'Change', title: 'Change', type: 'money' }, { key: 'Reference', title: 'Reference', value: (p) => [p.Reference, p.ChequeNumber, p.Bank, p.Note].filter(Boolean).join(', ') },
];

/** Why a button is not there, so that nobody has to guess. */
function whyNoVoid(data) {
  if (data.pending) return 'This sale is still waiting to be sent. It can be voided once the server has it.';
  if (data.returns.length > 0) return 'Goods of this sale came back already, so it cannot be voided. Take back the rest.';
  if (!data.shiftOpen) return 'Its shift is closed, so it cannot be voided. Take the goods back and give the money back today.';
  return '';
}

export function Sale({ store, ctx, run, navigate, params }) {
  const till = useTill(store, ctx);
  const read = useLoad(() => readSale(store, params.id), [store, params.id]);
  const lists = useLists(store, ['payMethod']);
  const [open, setOpen] = useState('');
  const toast = useToast();
  const data = read.value;
  const sale = data?.sale;
  const nameOf = (id) => till.staff.find((p) => p.id === id)?.Name ?? '';
  const close = () => setOpen('');
  const finished = sale?.state === 'Completed' && sale.Kind !== 'Return';
  const noVoid = finished ? whyNoVoid(data) : '';
  const ownEntry = isManager(ctx) && data?.by === ctx.user.id;
  // The one who agrees voids it themselves, so the note is in their name.
  const voidIt = async ({ reason, approvedBy, as }) => {
    const input = { sale: sale.id, reason, voidedBy: approvedBy, by: approvedBy, log: { action: 'Sale voided', subject: named('Sale', sale.Number), id: sale.id, reason, approvedBy, detail: money(sale.Total, { currency: true }) } };
    await actAs(store, as, (other) => submit(other, voidNoted, input, ctx));
    toast.good({ title: `${sale.Number ? `Sale ${sale.Number}` : 'The new sale'} is voided`, detail: 'The goods are back in stock and the money is out of the drawer figures.' });
    read.reload();
    setOpen('void-slip');
  };
  const given = { store, ctx, run, staff: till.staff, me: till.me, methods: lists.value?.payMethod ?? [], onClose: close };
  return html`<${Screen} title=${sale ? named(sale.Kind === 'Return' ? 'Return' : 'Sale', sale.Number) : 'Sale'} sub=${sale && showTime(sale.CompletedAt ?? sale.OpenedAt)}
    more=${sale && html`${sale.state === 'Voided' ? html`<${Button} icon="print" onClick=${() => setOpen('void-slip')}>Print the void slip<//>` : sale.state !== 'Cancelled' && html`<${Button} icon="print" onClick=${() => setOpen('slip')}>Print a copy<//>`}
      ${finished && sale.DeliverTo && html`<${DeliveryButtons} onOpen=${setOpen} />`}
      ${finished && !data.pending && till.holds && html`<${Button} icon="undo" onClick=${() => setOpen('return')}>Take goods back<//>`}
      ${finished && !noVoid && html`<${Button} danger onClick=${() => setOpen('void')}>Void<//>`}
      <${Button} quiet onClick=${() => navigate('pos-sales')}>All sales<//>`}
    main=${finished && above(data.owed) && till.holds && html`<${Button} main onClick=${() => setOpen('collect')}>Collect ${money(data.owed)}<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${finished && (till.holds || above(data.owed)) && html`<${ShiftNotice} ...${{ till, ctx, navigate }} what="Goods can be taken back, and money collected, only while your shift is open." />`}
      <${SaleStory} data=${data} cashier=${cashierName(till.staff, sale)} nameOf=${nameOf} navigate=${navigate} />
      ${noVoid && html`<p class="hint">${noVoid}</p>`}
      <${Panel} title=${sale.Kind === 'Return' ? 'What came back' : 'What was sold'}><${DataTable} caption="Items" columns=${filled(lineColumns, data.lines, ['Description', 'Qty', 'Unit', 'UnitPrice', 'LineTotal'])} rows=${data.lines} empty=${{ title: 'No items', body: 'This entry was dropped before anything was sold.' }} /><//>
      <${Columns} min=${340}>
        ${data.lines.length > 0 && html`<${Panel} title="The sum"><${Sums} label="The sum" rows=${totalRows(data.lines, { isReturn: sale.Kind === 'Return', saysVat: data.saysVat })} /><//>`}
      <//>
      <${Panel} title="Payments"><${DataTable} caption="Payments" columns=${filled(paymentColumns(new Map(given.methods.map((m) => [m.id, m]))), data.payments, ['Number', 'PaidAt', 'Method', 'Amount'])} rows=${data.payments} rowTone=${(p) => (p.state === 'Voided' ? 'bad' : '')} empty=${{ title: 'No payments' }} /><//>
      ${data.returns.length > 0 && html`<${Panel} title="Goods that came back">${data.returns.map((r) => html`<${Row} key=${r.sale.id}><${Button} onClick=${() => navigate('pos-sale', { id: r.sale.id })}>${named('Return', r.sale.Number)}<//>
        <span>${showDate(r.sale.BusinessDate, 'short')}: ${r.lines.map((l) => `${qty(dec(l.Qty).neg())} ${l.Description}`).join(', ')}, ${money(sum(r.lines.map((l) => l.LineTotal)).neg())}. ${r.sale.Reason}</span><//>`)}<//>`}
    <//>`}<//>
    <${DeliveryPrint} which=${open} store=${store} ctx=${ctx} sale=${params.id} onClose=${close} />
    ${open === 'slip' && html`<${SlipPrint} store=${store} sale=${sale.id} copy onClose=${close} />`}
    ${open === 'void-slip' && html`<${VoidPrint} store=${store} sale=${sale} staff=${till.staff} onClose=${close} />`}
    ${open === 'collect' && html`<${CollectDialog} ...${given} sale=${sale.id} name=${customerName(data.customer)} owed=${data.owed} />`}
    ${open === 'return' && html`<${ReturnDialog} ...${given} data=${data} onDone=${(id) => navigate('pos-sale', { id })} />`}
    ${open === 'void' && html`<${ApproveDialog} ...${given} title=${`Void ${theOne('sale', sale.Number)}?`} submitLabel="Void the sale" second=${ownEntry} onYes=${voidIt} onClose=${() => setOpen((now) => (now === 'void' ? '' : now))}>
      <p>${money(sale.Total, { currency: true })} from ${showTime(sale.CompletedAt)}. The goods go back to stock and the money goes back to the customer. The sale stays in the list, marked as voided.</p>
      ${ownEntry && html`<${Notice} tone="info" title="You made this sale yourself">Another supervisor has to void it. If nobody else is there, take the goods back instead.<//>`}<//>`}
  <//>`;
}

function SaleStory({ data, cashier, nameOf, navigate }) {
  const { sale, customer, original, owed, lines } = data;
  const ids = [...new Set(lines.filter((l) => l.DiscountIds).map((l) => `${DISCOUNT_KINDS[l.DiscountKind]} ID ${l.DiscountIds}${l.DiscountNames ? `, ${l.DiscountNames}` : ''}`))];
  return html`<${Stack}>
    ${sale.state === 'Voided' && html`<${Notice} tone="bad" title=${`Voided ${showTime(sale.VoidedAt)} by ${nameOf(sale.VoidedBy) || 'a supervisor'}`}>${sale.VoidReason}<//>`}
    ${sale.state === 'Cancelled' && html`<${Notice} tone="info" title="Dropped before it was paid">${sale.EndReason}<//>`}
    ${original && html`<${Notice} tone="info" title=${`Goods back from ${theOne('sale', original.data.Number)}`} action=${html`<${Button} onClick=${() => navigate('pos-sale', { id: original.id })}>Open the sale<//>`}>${sale.Reason}<//>`}
    <${Facts} items=${[
      ['Status', html`<${SaleTag} sale=${{ ...sale, pending: data.pending }} />`], ['Customer', customerName(customer) || sale.CustomerName || 'Walk-in'], ['Cashier', cashier], ['Shift', data.shiftNumber ?? NO_NUMBER],
      sale.ApprovedBy && ['Approved by', nameOf(sale.ApprovedBy)], sale.DueDate && ['To be paid by', showDate(sale.DueDate)], above(owed) && ['Still owed', money(owed, { currency: true })], ids.length > 0 && ['Discount', ids.join('; ')], sale.Label && ['Held as', sale.Label],
      sale.DeliverTo && ['Deliver to', sale.DeliverTo], sale.DeliverTo && sale.DeliverOn && ['Deliver on', showDate(sale.DeliverOn)], sale.DeliverTo && sale.DeliveryNote && ['Instruction', sale.DeliveryNote]]} />
  <//>`;
}
