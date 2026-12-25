import { html, Dialog, Form, Stack, Columns, SearchPicker, Select, TextInput, MoneyInput, QuantityInput, DateInput, Panel, useForm, useMemo, dec, money, showDate } from '../../../shell/kit.mjs';
import { addCharge } from '../commands.mjs';
import { dayText, inUse, said, billOf } from './common.mjs';
import { AgreedBox, anyApprover, noApproval, runAgreed } from './approver.mjs';
import { DiscountFields, checkDiscount, isByHand, isByLaw, noDiscount, toDiscount } from './discount.mjs';
import { PricePreview, usePrice } from './price.mjs';

const FREE = [
  { id: 'kind:ExtraBed', title: 'Extra bed', kind: 'ExtraBed' }, { id: 'kind:ExtraBreakfast', title: 'Extra breakfast', kind: 'ExtraBreakfast' },
  { id: 'kind:LateCheckOut', title: 'Late check-out', kind: 'LateCheckOut' }, { id: 'kind:Restaurant', title: 'Restaurant bill', kind: 'Restaurant' },
  { id: 'kind:Other', title: 'Other charge', kind: 'Other', sub: 'Type what it is and the price' }, { id: 'kind:Deduction', title: 'Deduction', kind: 'Deduction', sub: 'Takes an amount off the bill' },
];

const DATED = ['Item', 'Package', 'Other', 'Restaurant'];

/** Everything that can be charged, in one list to search. */
function chargeables(lists, rooms) {
  const rate = lists.roomRate.find((r) => rooms.some((room) => room.RoomType === r.RoomType) && r.DefaultFor) ?? {};
  const known = { ExtraBed: rate.ExtraBed, ExtraBreakfast: rate.ExtraBreakfast };
  return [
    ...inUse(lists.item).filter((i) => i.Kind !== 'Material').map((i) => ({ id: i.id, kind: 'Item', code: i.Code, title: i.Name, sub: i.Unit, price: i.Price, aside: money(i.Price) })),
    ...inUse(lists.hotelPackage).map((p) => ({ id: p.id, kind: 'Package', title: p.Name, sub: 'Package', price: p.Price, aside: money(p.Price) })),
    ...FREE.map((f) => ({ ...f, price: known[f.kind], aside: money(known[f.kind]) })),
  ];
}

/** The ID numbers already on the bill, so that nobody has to type them twice. */
export function knownDiscount(lines) {
  const line = lines.find((l) => isByLaw(l.DiscountKind) && l.DiscountIds);
  if (!line) return null;
  const ids = String(line.DiscountIds).split(/\s*[;,\n]\s*/).filter(Boolean);
  const names = String(line.DiscountNames ?? '').split(/\s*[;\n]\s*/);
  return { kind: line.DiscountKind, people: String(line.People ?? 1), entitled: String(line.Entitled ?? 1), cards: ids.map((id, i) => ({ id, name: names[i] ?? '' })) };
}
export const withKnown = (known) => (next) => (known && next.group === known.kind && next.cards.every((c) => !c.id) ? { ...next, ...known } : next);

function toInput(v, found, booking, draft, staff) {
  const minus = found.kind === 'Deduction';
  const price = v.unitPrice || '0';
  return {
    booking, kind: found.kind, item: found.kind === 'Item' ? found.id : null, package: found.kind === 'Package' ? found.id : null,
    description: v.description.trim() || found.title, qty: minus ? '1' : v.qty || '1', unitPrice: minus ? dec(price).neg().toFixed(2) : found.kind === 'LateCheckOut' ? v.unitPrice || null : price,
    ...(v.date && DATED.includes(found.kind) && { date: v.date }), guests: found.kind === 'Package' && v.guests ? Number(v.guests) : null,
    takenFrom: minus ? v.takenFrom || null : null, discount: minus ? null : toDiscount(v.discount, { draft }),
    reason: v.reason.trim() || (draft ? 'Preview' : ''), ...(draft && { approvedBy: anyApprover(staff) }),
  };
}

const isLower = (v, found) => ['Item', 'Package'].includes(found.kind) && !dec(found.price ?? 0).isZero() && /^\d+(\.\d+)?$/.test(v.unitPrice) && dec(v.unitPrice).cmp(dec(found.price)) < 0;

export function ChargeDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const list = useMemo(() => chargeables(lists, lists.room.filter((r) => (booking.rooms ?? []).includes(r.Code))), [lists]);
  const known = knownDiscount(data.lines);
  const eventDay = data.nights.filter((n) => n.isDay && n.Night >= ctx.businessDate).map((n) => n.Night).sort()[0];
  const charges = data.lines.filter((l) => l.Kind !== 'Deduction' && !l.Sale && !l.isReversal && !l.isReversed);
  const fill = withKnown(known);
  const pick = (id) => list.find((c) => c.id === id);
  const isAgreed = (v) => { const one = pick(v.what); return Boolean(one) && (one.kind === 'Deduction' || isLower(v, one) || isByHand(v.discount)); };
  const form = useForm({
    initial: { what: '', date: eventDay ?? '', description: '', qty: '1', unitPrice: '', guests: '', takenFrom: '', reason: '', ...noApproval, discount: noDiscount },
    check: (v) => ({
      description: pick(v.what)?.id === 'kind:Other' && !v.description.trim() && 'Type what the charge is for.',
      discount: pick(v.what)?.kind !== 'Deduction' && checkDiscount(v.discount),
    }),
    submit: async (v) => {
      const found = pick(v.what);
      await runAgreed({ store, ctx, run, staff: lists.staff }, addCharge, toInput(v, found, booking.id, false), v, isAgreed(v), { saved: said(`${v.description.trim() || found.title} added to ${billOf(booking)}`, 'If it was a mistake, open the charge and void it.') });
      onClose();
    },
  });
  const v = form.values;
  const found = pick(v.what);
  const late = found?.kind === 'LateCheckOut';
  const readable = found && (/^\d+(\.\d+)?$/.test(v.unitPrice) || (late && !v.unitPrice)) && /^\d+(\.\d+)?$/.test(v.qty);
  const price = usePrice(store, ctx, addCharge, readable ? toInput(v, found, booking.id, true, lists.staff) : null);
  const discount = form.field('discount');
  return html`<${Dialog} open title="Add a charge" onClose=${onClose}>
    <${Form} form=${form} submitLabel="Add to the bill" onCancel=${onClose}><${Stack}>
      <${SearchPicker} label="What is it for?" required autoFocus options=${list} ...${form.field('what')} placeholder="Laundry, extra bed, late check-out"
        onPick=${(o) => form.set({ what: o.id, unitPrice: o.price === undefined || o.price === null ? '' : dec(o.price).toFixed(2), description: '', qty: '1' })} />
      ${found && html`
        <${Columns} min=${170}>
          ${found.kind !== 'Deduction' && html`<${QuantityInput} label="How many" min="0.001" buttons required ...${form.field('qty')} />`}
          <${MoneyInput} label=${found.kind === 'Deduction' ? 'Amount to take off' : 'Price each'} min="0" required=${!late} hint=${late ? 'Leave this empty to use the house rule from Setup, for all the rooms of the last night together.' : undefined} ...${form.field('unitPrice')} />
          ${found.kind === 'Package' && html`<${QuantityInput} label="Number of guests" places=${0} min="1" hint="Guests above the number in the package are added." ...${form.field('guests')} />`}
        <//>
        <${TextInput} label=${found.id === 'kind:Other' || found.id === 'kind:Deduction' ? 'What is it?' : 'Words on the bill'} placeholder=${found.title} required=${found.id === 'kind:Other'} ...${form.field('description')} />
        ${eventDay && DATED.includes(found.kind) && html`<${DateInput} label="Day it is for" required min=${ctx.businessDate} hint=${v.date === eventDay ? 'The day of the event.' : `The event is on ${showDate(eventDay)}.`} ...${form.field('date')} />`}
        ${found.kind === 'Deduction' && data.saysVat && charges.length > 1 && html`<${Select} label="Taken from" hint="The deduction has the VAT of what it is taken from." options=${[{ value: '', label: 'The whole bill' }, ...charges.map((l) => ({ value: l.id, label: `${l.Description}${l.Night ? `, ${dayText(l.Night)}` : ''}, ${money(l.LineTotal)}` }))]} ...${form.field('takenFrom')} />`}
        ${found.kind !== 'Deduction' && html`<${DiscountFields} ...${discount} onValue=${(next) => discount.onValue(fill(next))} />`}
        <${AgreedBox} ...${{ store, ctx, form, staff: lists.staff }} when=${isAgreed(v)} reasonLabel=${found.kind === 'Deduction' ? 'Why is it taken off?' : 'Why is the price lower?'} />
        <${Panel} title="Price"><${PricePreview} price=${price} waiting="Type the price to see the amount." /><//>`}
    <//><//>
  <//>`;
}
