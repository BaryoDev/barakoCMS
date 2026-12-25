// One sale: what was sold, how it was paid, who did what, and what can still be done with it.
import { html, Button, DataTable, Facts, Loading, Notice, Panel, Row, Screen, Stack, Columns, dec, money, qty, showDate, showTime, sum, useLoad, useState, useToast } from '../../../shell/kit.mjs';
import { run as submit } from '../../../engine/run.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { isCollectedOn } from '../../shared/collected.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { listAll } from '../../inventory/commands/common.mjs';
import { idsUntil } from '../commands/sell.mjs';
import { loadSale, positionOf } from '../commands/money.mjs';
import { cashierName } from '../reports/sales.mjs';
import { SalePaper, factsOf, lineColumns, noteColumns, paymentColumns } from './sale-paper.mjs';
import { SaleTag, ShiftNotice, above, customerName, named, seesShop, theOne, useLists, useTill } from './common.mjs';
import { ApproveDialog, actAs, isManager } from './approve.mjs';
import { CollectDialog } from './collect.mjs';
import { DeliveryButtons, DeliveryPrint } from './delivery-papers.mjs';
import { askedBy } from '../../shared/approval.mjs';
import { ReturnDialog } from './sale-return.mjs';
import { voidNoted } from './noted.mjs';
import { SlipPrint, VoidPrint } from './slip.mjs';
import { totalRows } from './sell-parts.mjs';

/** What was written down about this sale, also before it had this number: a line taken off, a price changed, a discount. */
async function notesOf(store, sale) {
  if (!store.definition('auditNote') || !store.can('read', 'auditNote')) return [];
  const lists = await Promise.all(idsUntil(sale).map((SubjectId) => listAll(store, 'auditNote', { where: { SubjectId } })));
  const notes = lists.flat().sort((a, b) => (a.At < b.At ? -1 : 1));
  if (!store.definition('approval') || !store.can('read', 'approval')) return notes;
  return Promise.all(notes.map(async (note) => ({ ...note, Staff: askedBy(note, note.Approval && (await store.get(note.Approval))?.data) })));
}

export async function readSale(store, id) {
  const loaded = await loadSale(store, id);
  const [entry, notes, staff, shift, customer, original] = await Promise.all([store.get(id), notesOf(store, loaded.sale), listAll(store, 'staff'), store.get(loaded.sale.Shift), loaded.sale.Customer ? store.get(loaded.sale.Customer) : null, loaded.sale.ReturnOf ? store.get(loaded.sale.ReturnOf) : null]);
  const day = { from: loaded.sale.BusinessDate, to: loaded.sale.BusinessDate };
  const nameOf = (person) => staff.find((p) => p.id === person)?.Name ?? '';
  return {
    ...loaded, payments: loaded.payments.map((p) => ({ ...p, isCollected: isCollectedOn(loaded.sale)(p) })), lines: loaded.lines.map((line) => ({ ...line, approver: nameOf(line.ApprovedBy) })), notes: notes.map((n) => ({ ...n, by: nameOf(n.Staff), approver: nameOf(n.ApprovedBy) })), saysVat: await saysVat(store, day, loaded.lines), by: entry.createdBy, pending: entry.pending === true, shiftOpen: shift?.state === 'Open', shiftNumber: shift?.data.Number, customer: customer?.data ?? null, original, owed: positionOf(loaded).owed,
  };
}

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
      ${seesShop(ctx.user) && html`<${Button} icon="print" onClick=${() => setOpen('office')}>Print for the office<//>`}
      ${finished && sale.DeliverTo && html`<${DeliveryButtons} onOpen=${setOpen} />`}
      ${finished && !data.pending && till.holds && html`<${Button} icon="undo" onClick=${() => setOpen('return')}>Take goods back<//>`}
      ${finished && !noVoid && html`<${Button} danger onClick=${() => setOpen('void')}>Void<//>`}
      <${Button} quiet onClick=${() => navigate('pos-sales')}>All sales<//>`}
    main=${finished && above(data.owed) && till.holds && html`<${Button} main onClick=${() => setOpen('collect')}>Collect ${money(data.owed)}<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${finished && (till.holds || above(data.owed)) && html`<${ShiftNotice} ...${{ till, ctx, navigate }} what="Goods can be taken back, and money collected, only while your shift is open." />`}
      <${SaleStory} data=${data} cashier=${cashierName(till.staff, sale)} nameOf=${nameOf} navigate=${navigate} />
      ${noVoid && html`<p class="hint">${noVoid}</p>`}
      <${Panel} title=${sale.Kind === 'Return' ? 'What came back' : 'What was sold'}><${DataTable} caption="Items" columns=${lineColumns(data.lines)} rows=${data.lines} empty=${{ title: 'No items', body: 'This entry was dropped before anything was sold.' }} /><//>
      <${Columns} min=${340}>
        ${data.lines.length > 0 && html`<${Panel} title="The sum"><${Sums} label="The sum" rows=${totalRows(data.lines, { isReturn: sale.Kind === 'Return', saysVat: data.saysVat })} /><//>`}
      <//>
      <${Panel} title="Payments"><${DataTable} caption="Payments" columns=${paymentColumns(given.methods, data.payments)} rows=${data.payments} rowTone=${(p) => (p.state === 'Voided' ? 'bad' : '')} empty=${{ title: 'No payments' }} /><//>
      ${data.notes.length > 0 && html`<${Panel} title="Changed and agreed to"><${DataTable} caption="Changed and agreed to" columns=${noteColumns(data.notes)} rows=${data.notes} /><//>`}
      ${data.returns.length > 0 && html`<${Panel} title="Goods that came back">${data.returns.map((r) => html`<${Row} key=${r.sale.id}><${Button} onClick=${() => navigate('pos-sale', { id: r.sale.id })}>${named('Return', r.sale.Number)}<//>
        <span>${showDate(r.sale.BusinessDate, 'short')}: ${r.lines.map((l) => `${qty(dec(l.Qty).neg())} ${l.Description}`).join(', ')}, ${money(sum(r.lines.map((l) => l.LineTotal)).neg())}. ${r.sale.Reason}</span><//>`)}<//>`}
    <//>`}<//>
    <${DeliveryPrint} which=${open} store=${store} ctx=${ctx} sale=${params.id} onClose=${close} />
    ${open === 'office' && html`<${SalePaper} ...${{ store, ctx, data, nameOf }} methods=${given.methods} cashier=${cashierName(till.staff, sale)} onClose=${close} />`}
    ${open === 'slip' && html`<${SlipPrint} store=${store} sale=${sale.id} copy onClose=${close} />`}
    ${open === 'void-slip' && html`<${VoidPrint} store=${store} sale=${sale} staff=${till.staff} onClose=${close} />`}
    ${open === 'collect' && html`<${CollectDialog} ...${given} customer=${sale.Customer} sale=${sale.id} name=${customerName(data.customer)} owed=${data.owed} />`}
    ${open === 'return' && html`<${ReturnDialog} ...${given} data=${data} onDone=${(id) => navigate('pos-sale', { id })} />`}
    ${open === 'void' && html`<${ApproveDialog} ...${given} title=${`Void ${theOne('sale', sale.Number)}?`} submitLabel="Void the sale" second=${ownEntry} onYes=${voidIt} onClose=${() => setOpen((now) => (now === 'void' ? '' : now))}>
      <p>${money(sale.Total, { currency: true })} from ${showTime(sale.CompletedAt)}. The goods go back to stock and the money goes back to the customer. The sale stays in the list, marked as voided.</p>
      ${ownEntry && html`<${Notice} tone="info" title="You made this sale yourself">Another supervisor has to void it. If nobody else is there, take the goods back instead.<//>`}<//>`}
  <//>`;
}

function SaleStory({ data, cashier, nameOf, navigate }) {
  const { sale, original } = data;
  return html`<${Stack}>
    ${sale.state === 'Voided' && html`<${Notice} tone="bad" title=${`Voided ${showTime(sale.VoidedAt)}, approved by ${nameOf(sale.VoidedBy) || 'a supervisor'}`}>${sale.VoidReason}<//>`}
    ${sale.state === 'Cancelled' && html`<${Notice} tone="info" title="Dropped before it was paid">${sale.EndReason}<//>`}
    ${original && html`<${Notice} tone="info" title=${`Goods back from ${theOne('sale', original.data.Number)}`} action=${html`<${Button} onClick=${() => navigate('pos-sale', { id: original.id })}>Open the sale<//>`}>${sale.Reason}<//>`}
    <${Facts} items=${factsOf(data, cashier, nameOf).map(([label, text]) => [label, label === 'Status' ? html`<${SaleTag} sale=${{ ...sale, pending: data.pending }} />` : text])} />
  <//>`;
}
