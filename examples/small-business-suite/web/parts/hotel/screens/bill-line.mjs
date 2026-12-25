import { html, Dialog, Button, Facts, Stack, Row, Notice, Form, TextInput, MoneyInput, QuantityInput, Columns, SearchPicker, Loading, useForm, useState, useLoad, checkMoney, checkQuantity, dec, money, qty, showDate, showTime } from '../../../shell/kit.mjs';
import { voidCharge, correctCharge, transferCharge } from '../commands.mjs';
import { Approver, VoidDialog, noApproval, runAgreed } from './approver.mjs';
import { DISCOUNT_KINDS, said, billOf } from './common.mjs';
import { useChange } from './bill-change.mjs';
import { openBookings } from './open-bookings.mjs';
import { Sums } from './sums.mjs';

const isExtra = (l) => l.Package && l.Description.endsWith(', extra guests');
const some = (x) => !dec(x || 0).isZero();

export function LineDialog(props) {
  const line = [...props.data.lines, ...props.data.voided.lines].find((l) => l.id === props.subject);
  const [step, setStep] = useState('show');
  if (!line) return null;
  if (step === 'void') return html`<${VoidLine} ...${props} line=${line} />`;
  if (step === 'correct') return html`<${Correct} ...${props} line=${line} />`;
  if (step === 'transfer') return html`<${Transfer} ...${props} line=${line} />`;
  return html`<${Show} ...${props} line=${line} go=${setStep} />`;
}

function Show({ line, onClose, go, lists }) {
  const open = line.canChange;
  return html`<${Dialog} open title=${line.Description} onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Close<//>`}><${Stack}>
    ${line.state === 'Voided' && html`<${Notice} tone="neutral" title="This charge was voided">${line.VoidReason}<//>`}
    ${line.isReversal && html`<${Notice} tone="neutral" title="This takes back an earlier charge">It was posted to correct a charge from an earlier day.<//>`}
    ${line.isReversed && html`<${Notice} tone="neutral" title="This charge was corrected later">A line that takes it back is on the same bill.<//>`}
    <${Facts} items=${[
      ['Date', showDate(line.BusinessDate)], line.Room && ['Room', lists.room.find((r) => r.id === line.Room)?.Code], ['Posted', showTime(line.createdAt)],
      line.saleNumber && ['Sale at the till', line.saleNumber], line.postedBy && ['Posted by', line.postedBy], line.approvedBy && ['Approved by', line.approvedBy],
      line.DiscountKind && line.DiscountKind !== 'None' && ['Discount', DISCOUNT_KINDS[line.DiscountKind]],
      line.DiscountIds && ['ID numbers', line.DiscountIds], line.DiscountNames && ['Names', line.DiscountNames],
      line.Entitled && ['Entitled', `${line.Entitled} of ${line.People}`]]} />
    <${Sums} rows=${[
      [`${qty(line.Qty)} x ${money(line.UnitPrice)}`, line.Gross], some(line.LessVat) && ['Less VAT', dec(line.LessVat).neg()],
      some(line.StatutoryDiscount) && [`Less ${dec(line.DiscountRate).mul(100).toString()} percent`, dec(line.StatutoryDiscount).neg()],
      some(line.OtherDiscount) && ['Less discount', dec(line.OtherDiscount).neg()], !line.PriceIncludesVat && some(line.VatAmount) && ['Plus VAT', line.VatAmount],
      some(line.ServiceCharge) && ['Plus service charge', line.ServiceCharge], ['Amount', line.LineTotal, 'total'],
      line.PriceIncludesVat && some(line.VatAmount) && ['VAT inside', line.VatAmount, 'note']]} />
    ${open && html`<${Row}>
      <${Button} icon="edit" onClick=${() => go('correct')}>Correct it<//>
      <${Button} onClick=${() => go('transfer')}>Move to another bill<//>
      <${Button} danger onClick=${() => go('void')}>Void<//>
    <//>`}
  <//><//>`;
}

function VoidLine({ store, ctx, lists, data, run, line, onClose }) {
  // The command itself says what goes with this charge: extra guests of a package, deductions, service charge.
  const change = useChange(store, ctx, voidCharge, { booking: data.booking.id, line: line.id, reason: 'Preview' }, data.lines, lists.staff);
  const amount = money(change?.next ? change.now.sub(change.next) : line.LineTotal, { currency: true });
  const inside = [some(line.ServiceCharge) && 'service charge', (some(line.StatutoryDiscount) || some(line.OtherDiscount) || some(line.LessVat)) && 'discount'].filter(Boolean).join(' and ');
  const guests = isExtra(line) ? null : data.lines.find((l) => isExtra(l) && l.Package === line.Package && !l.isReversal && !l.isReversed);
  const off = data.lines.filter((l) => l.Kind === 'Deduction' && l.TakenFrom === line.id && !l.isReversal && !l.isReversed);
  const along = off.map((l) => ` The deduction ${l.Description} of ${money(dec(l.LineTotal).abs(), { currency: true })} was made from it and is taken off too.`).join('');
  return html`<${VoidDialog} ...${{ store, ctx, run }} staff=${lists.staff} title=${`Void ${line.Description}?`} body=${!change ? 'One moment, the amount that comes off is being worked out.' : `${amount} comes off the bill${inside && `, ${inside} included`}.${guests ? ` That is ${money(line.LineTotal, { currency: true })} for the package and ${money(guests.LineTotal, { currency: true })} for the ${guests.Qty} extra guests.` : ''}${along} The charge stays in the record, crossed out.`} ask="Why is it voided?" submitLabel="Void the charge" onClose=${onClose}
    command=${voidCharge} input=${{ booking: data.booking.id, line: line.id }} saved=${said(`${line.Description} voided`, `${amount} was taken off ${billOf(data.booking)}.`)} />`;
}

function Correct({ store, ctx, data, run, line, lists, onClose }) {
  const pack = line.Package && !isExtra(line) && lists.hotelPackage.find((p) => p.id === line.Package);
  const extra = pack && data.lines.find((l) => l.Package === line.Package && l.id !== line.id && !l.isReversal && !l.isReversed);
  const guests = pack ? String((pack.GuestsIncluded ?? 0) + (extra?.Qty ?? 0)) : '';
  const nightly = Boolean(line.RoomNight);
  const isLower = (x) => Boolean(!checkMoney(x.unitPrice) && !checkQuantity(x.qty) && x.unitPrice && x.qty && dec(x.qty).mul(dec(x.unitPrice)).cmp(dec(line.Qty).mul(dec(line.UnitPrice))) < 0);
  const form = useForm({
    initial: { qty: String(line.Qty), unitPrice: dec(line.UnitPrice).toFixed(2), description: line.Description, reason: '', guests, ...noApproval },
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, correctCharge, { booking: data.booking.id, line: line.id, reason: v.reason.trim(), change: { ...(pack && v.guests !== guests ? { guests: v.guests } : {}), ...(nightly ? {} : { qty: v.qty }), unitPrice: v.unitPrice, description: v.description.trim() } }, v, isLower(v),
        { saved: { title: `${v.description.trim()} corrected on ${billOf(data.booking)}`, detail: 'The earlier charge stays in the record.' } });
      onClose();
    },
  });
  const v = form.values;
  return html`<${Dialog} open title=${`Correct ${line.Description}`} onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save the correction" onCancel=${onClose}><${Stack}>
      <${Columns} min=${170}>
        ${!nightly && html`<${QuantityInput} label="How many" min="0.001" buttons required ...${form.field('qty')} />`}
        <${MoneyInput} label=${nightly ? 'Price of the night' : 'Price each'} min=${line.Kind === 'Deduction' ? undefined : '0'} allowNegative=${line.Kind === 'Deduction'} required ...${form.field('unitPrice')} />
        ${pack && html`<${QuantityInput} label="Number of guests" places=${0} min="1" buttons hint=${`${pack.GuestsIncluded ?? 0} are in the price, each one more is ${money(pack.ExtraGuestPrice)}.`} ...${form.field('guests')} />`}
      <//>
      <${TextInput} label="Words on the bill" required ...${form.field('description')} />
      <${TextInput} label="Why is it corrected?" required ...${form.field('reason')} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${isLower(v)} />
    <//><//>
  <//>`;
}

function Transfer({ store, ctx, data, run, lists, line, onClose }) {
  const open = useLoad(() => openBookings(store, ctx.businessDate), [store, ctx.businessDate]);
  const options = (open.value ?? []).filter((b) => b.id !== data.booking.id);
  const form = useForm({
    initial: { to: '', reason: '', ...noApproval },
    submit: async (v) => {
      const other = options.find((o) => o.id === v.to);
      await runAgreed({ store, ctx, run, staff: lists.staff }, transferCharge, { line: line.id, toBooking: v.to, reason: v.reason.trim() }, v, false, { saved: said(`${line.Description} moved to ${other.title}`, `It is now on ${billOf(other)}.`) });
      onClose();
    },
  });
  return html`<${Dialog} open title=${`Move ${line.Description}`} onClose=${onClose}><${Loading} of=${open}>${() => html`
    <${Form} form=${form} submitLabel="Move the charge" onCancel=${onClose}><${Stack}>
      <${SearchPicker} label="To the bill of" required options=${options} placeholder="Type a name or bill number" ...${form.field('to')} />
      <${TextInput} label="Why?" required placeholder="Company pays the laundry" ...${form.field('reason')} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${false} />
    <//><//>`}<//>
  <//>`;
}
