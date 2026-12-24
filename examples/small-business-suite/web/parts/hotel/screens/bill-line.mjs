import { html, Dialog, Button, Facts, Stack, Row, Notice, Form, TextInput, MoneyInput, QuantityInput, Columns, SearchPicker, Loading, useForm, useState, useConfirm, useAction, useList, dec, money, showDate, showTime } from '../../../shell/kit.mjs';
import { voidCharge, correctCharge, transferCharge } from '../commands.mjs';
import { DISCOUNT_KINDS, flat, stayText } from './common.mjs';
import { Sums } from './sums.mjs';

const some = (x) => !dec(x || 0).isZero();

export function LineDialog(props) {
  const line = [...props.data.lines, ...props.data.voided.lines].find((l) => l.id === props.subject);
  const [step, setStep] = useState('show');
  if (!line) return null;
  if (step === 'correct') return html`<${Correct} ...${props} line=${line} />`;
  if (step === 'transfer') return html`<${Transfer} ...${props} line=${line} />`;
  return html`<${Show} ...${props} line=${line} go=${setStep} />`;
}

function Show({ data, run, line, onClose, go, lists }) {
  const ask = useConfirm();
  const act = useAction();
  const open = line.canChange;
  const remove = () => act.go(async () => {
    const yes = await ask({ title: `Void ${line.Description}?`, body: `${money(line.LineTotal, { currency: true })} comes off the bill. The charge stays in the record, crossed out.`, confirmLabel: 'Void the charge', danger: true, reason: 'Why is it voided?' });
    if (!yes) return;
    await run(voidCharge, { booking: data.booking.id, line: line.id, reason: yes.reason }, { saved: { title: `${line.Description} voided`, detail: `${money(line.LineTotal, { currency: true })} was taken off bill ${data.booking.Number}.` } });
    onClose();
  });
  return html`<${Dialog} open title=${line.Description} onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Close<//>`}><${Stack}>
    ${line.state === 'Voided' && html`<${Notice} tone="neutral" title="This charge was voided">${line.VoidReason}<//>`}
    ${line.isReversal && html`<${Notice} tone="neutral" title="This takes back an earlier charge">It was posted to correct a charge from an earlier day.<//>`}
    ${line.isReversed && html`<${Notice} tone="neutral" title="This charge was corrected later">A line that takes it back is on the same bill.<//>`}
    <${Facts} items=${[
      ['Date', showDate(line.BusinessDate)], line.Room && ['Room', lists.room.find((r) => r.id === line.Room)?.Code], ['Posted', showTime(line.createdAt)],
      line.DiscountKind && line.DiscountKind !== 'None' && ['Discount', DISCOUNT_KINDS[line.DiscountKind]],
      line.DiscountIds && ['ID numbers', line.DiscountIds], line.DiscountNames && ['Names', line.DiscountNames],
      line.Entitled && ['Entitled', `${line.Entitled} of ${line.People}`]]} />
    <${Sums} rows=${[
      [`${line.Qty} x ${money(line.UnitPrice)}`, line.Gross], some(line.LessVat) && ['Less VAT', dec(line.LessVat).neg()],
      some(line.StatutoryDiscount) && [`Less ${dec(line.DiscountRate).mul(100).toString()} percent`, dec(line.StatutoryDiscount).neg()],
      some(line.OtherDiscount) && ['Less discount', dec(line.OtherDiscount).neg()], !line.PriceIncludesVat && some(line.VatAmount) && ['Plus VAT', line.VatAmount],
      some(line.ServiceCharge) && ['Plus service charge', line.ServiceCharge], ['Amount', line.LineTotal, 'total'],
      line.PriceIncludesVat && some(line.VatAmount) && ['VAT inside', line.VatAmount, 'note']]} />
    ${open && html`<${Row}>
      <${Button} icon="edit" onClick=${() => go('correct')}>Correct it<//>
      <${Button} onClick=${() => go('transfer')}>Move to another bill<//>
      <${Button} danger busy=${act.busy} onClick=${remove}>Void<//>
    <//>`}
  <//><//>`;
}

function Correct({ data, run, line, onClose }) {
  const nightly = Boolean(line.RoomNight);
  const form = useForm({
    initial: { qty: String(line.Qty), unitPrice: dec(line.UnitPrice).toFixed(2), description: line.Description, reason: '' },
    submit: async (v) => {
      await run(correctCharge, { booking: data.booking.id, line: line.id, reason: v.reason.trim(), change: { ...(nightly ? {} : { qty: v.qty }), unitPrice: v.unitPrice, description: v.description.trim() } },
        { saved: { title: `${v.description.trim()} corrected on bill ${data.booking.Number}`, detail: 'The earlier charge stays in the record.' } });
      onClose();
    },
  });
  return html`<${Dialog} open title=${`Correct ${line.Description}`} onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save the correction" onCancel=${onClose}><${Stack}>
      <${Columns} min=${170}>
        ${!nightly && html`<${QuantityInput} label="How many" min="0.001" buttons required ...${form.field('qty')} />`}
        <${MoneyInput} label=${nightly ? 'Price of the night' : 'Price each'} min=${line.Kind === 'Deduction' ? undefined : '0'} allowNegative=${line.Kind === 'Deduction'} required ...${form.field('unitPrice')} />
      <//>
      <${TextInput} label="Words on the bill" required ...${form.field('description')} />
      <${TextInput} label="Why is it corrected?" required ...${form.field('reason')} />
    <//><//>
  <//>`;
}

function Transfer({ store, data, run, line, onClose }) {
  const open = useList(store, 'booking', { state: 'InHouse' });
  const reserved = useList(store, 'booking', { state: 'Reserved' });
  const options = [...open.rows, ...reserved.rows].map(flat).filter((b) => b.id !== data.booking.id).map((b) => ({ id: b.id, title: b.GuestName, code: b.Number, sub: `${b.Number}, ${stayText(b.Arrival, b.Departure)}` }));
  const form = useForm({
    initial: { to: '', reason: '' },
    submit: async (v) => {
      const other = options.find((o) => o.id === v.to);
      await run(transferCharge, { line: line.id, toBooking: v.to, reason: v.reason.trim() }, { saved: { title: `${line.Description} moved to ${other.title}`, detail: `It is now on bill ${other.code}.` } });
      onClose();
    },
  });
  return html`<${Dialog} open title=${`Move ${line.Description}`} onClose=${onClose}><${Loading} of=${open}>${() => html`
    <${Form} form=${form} submitLabel="Move the charge" onCancel=${onClose}><${Stack}>
      <${SearchPicker} label="To the bill of" required options=${options} placeholder="Type a name or bill number" ...${form.field('to')} />
      <${TextInput} label="Why?" required placeholder="Company pays the laundry" ...${form.field('reason')} />
    <//><//>`}<//>
  <//>`;
}
