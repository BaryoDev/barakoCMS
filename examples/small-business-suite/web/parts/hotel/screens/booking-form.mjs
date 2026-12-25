import { html, Screen, Panel, Stack, Columns, Choice, DateRange, QuantityInput, Select, TextInput, MoneyInput, Form, Loading, Notice, useEffect, useForm, useMemo, addDays, checkMoney } from '../../../shell/kit.mjs';
import { book, tooBig } from '../commands.mjs';
import { DrawerChoice, NoShift, useShift } from './drawer.mjs';
import { SOURCES, above, inUse, nightsText, said, useLists } from './common.mjs';
import { DiscountFields, checkDiscount, isByHand, isByLaw, noDiscount, toDiscount } from './discount.mjs';
import { GuestFields, checkGuest, noGuest, toCustomer, useGuests } from './guest-fields.mjs';
import { RoomPicker, pickOf, toRoom, useRooms } from './room-picker.mjs';
import { AgreedBox, anyApprover, noApproval, runAgreed, useSecret } from './approver.mjs';
import { belowList } from './own-price.mjs';
import { PricePreview, usePrice } from './price.mjs';

const start = (day) => ({
  kind: 'now', dates: { from: day, to: addDays(day, 1) }, rooms: [], guest: noGuest, adults: '1', children: '0', source: 'WalkIn', agent: '', notes: '', idShown: '',
  discount: noDiscount, depositMethod: '', deposit: '', depositReference: '', eventName: '', reason: '', ...noApproval,
});

const methodOf = (v, methods) => methods.find((m) => m.id === v.depositMethod);
const asksCheque = (method) => method?.Kind === 'Cheque';
const numberAsked = (method) => (asksCheque(method) ? 'Cheque number' : method?.NeedsReference ? 'Reference number' : '');

function toInput(v, { draft = false, staff, methods = [] } = {}) {
  const now = v.kind === 'now';
  return {
    customer: draft ? { LastName: 'Guest' } : toCustomer(v.guest),
    rooms: v.rooms.map(toRoom), arrival: v.dates.from, departure: v.dates.to, adults: Number(v.adults) || 1, children: Number(v.children) || 0,
    source: now ? 'WalkIn' : v.source, agent: v.agent || null, notes: v.notes.trim(),
    discount: toDiscount(v.discount, { draft }),
    eventName: v.eventName.trim(), reason: v.reason.trim() || (draft ? 'Preview' : ''), ...(draft && { approvedBy: anyApprover(staff) }),
    deposit: !draft && above(readable(v.deposit)) ? { method: v.depositMethod, amount: v.deposit, [asksCheque(methodOf(v, methods)) ? 'chequeNumber' : 'reference']: v.depositReference.trim() } : null,
    checkInNow: now, idShown: now ? v.idShown.trim() : '',
  };
}
const byAgent = (v) => v.kind !== 'now' && v.source === 'Agent';
const readable = (text) => (checkMoney(text) ? '0' : text || '0');

const check = (day, methods) => (v) => ({
  dates: !(v.dates.from < v.dates.to) ? 'Choose both dates.' : v.kind === 'now' && v.dates.from !== day ? 'A walk-in arrives today. Choose Coming later for another day.' : '',
  rooms: v.rooms.length ? '' : 'Choose at least one room.',
  guest: checkGuest(v.guest),
  discount: checkDiscount(v.discount),
  agent: byAgent(v) && !v.agent && 'Choose the agent.',
  depositMethod: above(readable(v.deposit)) && !v.depositMethod && 'Choose how the deposit is paid.',
  depositReference: above(readable(v.deposit)) && numberAsked(methodOf(v, methods)) && !v.depositReference.trim() && `Type the ${numberAsked(methodOf(v, methods)).toLowerCase()}.`,
});

export function BookingForm({ store, ctx, run, navigate, params }) {
  const lists = useLists(store, ['payMethod', 'agent', 'staff']);
  return html`<${Loading} of=${lists}>${() => html`<${Filled} ...${{ store, ctx, run, navigate, pick: params, lists: lists.value }} />`}<//>`;
}

function Filled({ store, ctx, run, navigate, pick, lists }) {
  const day = ctx.businessDate;
  const drawer = useShift(store, ctx);
  const { shift } = drawer;
  const methods = inUse(lists.payMethod).filter((m) => !['OnCredit', 'FromDeposit'].includes(m.Kind));
  const picked = pick.room ? { kind: pick.from === day ? 'now' : 'later', source: pick.from === day ? 'WalkIn' : 'Phone', dates: { from: pick.from, to: pick.to }, rooms: [pickOf({ id: pick.room, rates: [] })] } : {};
  const form = useForm({
    draft: 'hotel-booking',
    initial: { ...start(day), ...picked },
    check: check(day, methods),
    submit: async (v) => {
      const done = await runAgreed({ store, ctx, run, staff: lists.staff }, book, toInput(v, { methods }), asking.typed.current, isAgreed(v), {
        saved: said(v.kind === 'now' ? 'Booking saved and guest checked in' : 'Booking saved', v.kind === 'now' ? 'Take the payment here when the guest is ready.' : 'The rooms are held for these nights.'),
      });
      navigate('hotel-bill', { id: done.result.id });
      return done;
    },
  });
  // The guest typed earlier stays, the room and dates are the ones picked now.
  useEffect(() => { if (pick.room && form.restored) form.set(picked); }, []);
  const asking = useSecret(form);
  const v = form.values;
  const guests = useGuests(store, v.guest.id);
  const rooms = useRooms(store, v.dates.from, v.dates.to);
  const chosen = (rooms.value ?? []).filter((r) => v.rooms.some((p) => p.room === r.id));
  const isAgreed = (x) => isByHand(x.discount) || x.rooms.some((p) => belowList(p, chosen.find((r) => r.id === p.room)));
  const priced = v.rooms.length > 0 && v.dates.from < v.dates.to && chosen.every((r) => r.free);
  const draft = useMemo(() => (priced ? toInput(v, { draft: true, staff: lists.staff }) : null), [JSON.stringify(v), priced]);
  const price = usePrice(store, ctx, book, draft);

  // A discount by law is shared among the people in the room, so the head count follows what was typed above until it is changed there.
  const people = (patch) => {
    const next = { ...v, ...patch };
    form.set({ ...patch, discount: { ...v.discount, people: String((Number(next.adults) || 0) + (Number(next.children) || 0) || 1) } });
  };
  const setKind = (kind) => form.set({ kind, source: kind === 'now' ? 'WalkIn' : 'Phone', ...(kind === 'now' ? { dates: { from: day, to: v.dates.to > day ? v.dates.to : addDays(day, 1) } } : {}) });
  const field = form.field('rooms');
  const over = v.dates.from < v.dates.to && tooBig(toInput(v, { draft: true, staff: lists.staff }));

  return html`<${Screen} title="New booking" sub=${`${chosen.length ? `Room ${chosen.map((r) => r.Code).join(', ')}` : 'No room chosen yet'}${v.dates.from < v.dates.to ? `, ${nightsText(v.dates.from, v.dates.to)}` : ''}`}>
    <${Form} form=${form} big submitLabel=${`${v.kind === 'now' ? 'Save and check in' : 'Save booking'}${v.rooms.length > 1 ? `, ${v.rooms.length} rooms` : ''}`} hotkey="F9" onCancel=${() => navigate('hotel-desk')}>
      <${Panel} title="1. Dates"><${Stack}>
        <${Choice} label="The guest is" value=${v.kind} onValue=${setKind} options=${[{ value: 'now', label: 'Here now, walk in' }, { value: 'later', label: 'Coming later' }]} />
        <${DateRange} nights label="Stay" ...${form.field('dates')} />
      <//><//>
      <${Panel} title="2. Room"><${RoomPicker} entering=${v.kind === 'now'} run=${run} rooms=${rooms} picks=${v.rooms} onValue=${field.onValue} error=${field.error} />${over && html`<${Notice} tone="wait" title="Too much for one booking">${over}<//>`}<//>
      <${Panel} title="3. Guest"><${Stack}>
        <${GuestFields} guests=${guests} ...${form.field('guest')} />
        <${Columns} min=${200}>
          <${QuantityInput} label="Adults" places=${0} min="1" max="50" buttons required ...${form.field('adults')} onValue=${(adults) => people({ adults })} />
          <${QuantityInput} label="Children" places=${0} min="0" max="50" buttons ...${form.field('children')} onValue=${(children) => people({ children })} />
          ${v.kind === 'later' && html`<${Select} label="Booked by" options=${SOURCES.filter((s) => s.value !== 'WalkIn')} ...${form.field('source')} />`}
          ${lists.agent.length > 0 && html`<${Select} label="Agent" required=${byAgent(v)} options=${[{ value: '', label: byAgent(v) ? 'Choose one' : 'None' }, ...lists.agent.map((a) => ({ value: a.id, label: a.Name }))]} ...${form.field('agent')} />`}
        <//>
        ${v.kind === 'now' && html`<${TextInput} label="ID shown" placeholder="Passport, driver's licence" ...${form.field('idShown')} />`}
        ${chosen.some((r) => r.type?.Use === 'Function') && html`<${TextInput} label="Name of the event" placeholder="Family reunion" ...${form.field('eventName')} />`}
        <${TextInput} label="Notes" ...${form.field('notes')} />
      <//><//>
      <${Panel} title="4. Discount"><${Stack}><${DiscountFields} label="Does a discount apply?" each="night" ...${form.field('discount')} />
        ${isByLaw(v.discount.kind) && v.rooms.length > 1 && html`<p class="hint">With more than one room, the same head count is used in each room. For different rooms, save without a discount and give it on the bill.</p>`}
        <${AgreedBox} ...${{ store, ctx, form: asking, staff: lists.staff }} when=${isAgreed(v)} reasonLabel="Why is the price lower?" /><//><//>
      <${Panel} title="5. Price"><${PricePreview} price=${price} both=${v.discount.promo} paid=${readable(v.deposit)} waiting="Choose the dates and a room to see the price." /><//>
      <${Panel} title="6. Deposit, if any"><${Stack}>
        ${shift ? html`<${Columns} min=${200}>
          <${MoneyInput} label="Deposit now" min="0" ...${form.field('deposit')} />
          <${Select} label="Paid by" options=${methods.map((m) => ({ value: m.id, label: m.Name }))} ...${form.field('depositMethod')} />
          ${numberAsked(methodOf(v, methods)) && html`<${TextInput} label=${numberAsked(methodOf(v, methods))} required=${above(readable(v.deposit))} ...${form.field('depositReference')} />`}
        <//>${readable(v.deposit) && html`<${DrawerChoice} drawer=${drawer} />`}<p class="hint">Leave this empty to take the payment on the bill, which opens next.</p>` : html`<${NoShift} drawer=${drawer} navigate=${navigate}>You can save the booking now and take money later.<//>`}
      <//><//>
    <//>
  <//>`;
}
