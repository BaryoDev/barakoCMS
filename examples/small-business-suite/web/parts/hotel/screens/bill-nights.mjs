import { html, Dialog, Form, Stack, Columns, Choice, Select, MoneyInput, QuantityInput, TextInput, Notice, useForm, dec, money, checkMoney } from '../../../shell/kit.mjs';
import { changeRate, setBreakfast, setExtras } from '../commands.mjs';
import { inUse, said, billOf, named } from './common.mjs';
import { Approver, noApproval, runAgreed } from './approver.mjs';
import { Change, useChange } from './bill-change.mjs';
import { NightChoice } from './bill-rooms.mjs';

const nightsAhead = (data, ctx) => data.nights.filter((n) => n.Night >= ctx.businessDate);
const roomsOf = (nights, lists) => lists.room.filter((r) => nights.some((n) => n.Room === r.id));
const which = (v) => (v.which === 'some' ? { nights: v.nights } : {});
const checkNights = (v) => ({ which: v.which === 'some' && v.nights.length === 0 && 'Tick at least one night.' });

const NothingAhead = ({ title, onClose }) => html`<${Dialog} open title=${title} onClose=${onClose}><${Notice} tone="info" title="No night is left to change">A night that is over is corrected from its charge on the bill.<//><//>`;

function RoomChoice({ form, rooms }) {
  return rooms.length > 1 && html`<${Select} label="Room" required options=${rooms.map((r) => ({ value: r.id, label: r.Code }))} ...${form.field('room')} onValue=${(room) => form.set({ room, nights: [] })} />`;
}

export function NightPriceDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const ahead = nightsAhead(data, ctx);
  const rooms = roomsOf(ahead, lists);
  const form = useForm({
    initial: { room: rooms[0]?.id ?? '', which: 'all', nights: [], way: 'list', rate: '', price: '', reason: '', ...noApproval }, check: checkNights,
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, changeRate, toInput(v), v, lower || change?.asks, { saved: said(`Price changed on ${billOf(booking)}`, 'The earlier charges stay in the record.') });
      onClose();
    },
  });
  const v = form.values;
  const own = ahead.filter((n) => n.Room === v.room);
  const type = rooms.find((r) => r.id === v.room)?.RoomType;
  const rates = inUse(lists.roomRate).filter((r) => r.RoomType === type);
  const now = lists.roomRate.find((r) => r.id === own[0]?.Rate);
  const listed = own[0]?.Breakfast ? now?.WithBreakfast : now?.RoomOnly;
  const typed = v.way === 'typed' && v.price && !checkMoney(v.price);
  const lower = typed && dec(v.price).cmp(dec(listed ?? 0)) < 0;
  const toInput = (x, draft) => ({ booking: booking.id, room: x.room, ...which(x), ...(x.way === 'list' ? { rate: x.rate } : { price: x.price }), reason: x.reason.trim() || (draft ? 'Preview' : '') });
  const change = useChange(store, ctx, changeRate, v.room && (v.which === 'all' || v.nights.length) && (v.way === 'list' ? v.rate : typed) ? toInput(v, true) : null, data.lines, lists.staff);
  if (rooms.length === 0) return html`<${NothingAhead} title="Change the price of a night" onClose=${onClose} />`;
  return html`<${Dialog} open title="Change the price of a night" onClose=${onClose}><${Form} form=${form} submitLabel="Save the price" onCancel=${onClose}><${Stack}>
    <${RoomChoice} form=${form} rooms=${rooms} /><${NightChoice} form=${form} nights=${own} />
    <${Choice} label="New price" ...${form.field('way')} options=${[{ value: 'list', label: 'From the price list' }, { value: 'typed', label: 'Type a price' }]} />
    ${v.way === 'list' ? html`<${Select} label="Price" required placeholder="Choose a price" ...${form.field('rate')} options=${rates.map((r) => ({ value: r.id, label: `${r.Name}, ${money((own[0]?.Breakfast ? r.WithBreakfast : r.RoomOnly) ?? r.RoomOnly)}${r.id === now?.id ? ' (now)' : ''}` }))} />`
      : html`<${MoneyInput} label="Price a night" min="0" required hint=${listed ? `In the list: ${money(listed)}.` : undefined} ...${form.field('price')} />`}
    <${TextInput} label="Why?" required ...${form.field('reason')} />
    <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${lower || change?.asks} />
    <p class="hint">Breakfast, extra beds and any discount stay as they are. The discount is worked out again from the new price.</p>
    <${Change} change=${change} />
  <//><//><//>`;
}

export function BreakfastDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const ahead = nightsAhead(data, ctx);
  const rooms = roomsOf(ahead, lists).filter((r) => lists.roomType.find((t) => t.id === r.RoomType)?.Use !== 'Function');
  const countOf = (room, kind) => { const line = data.lines.find((l) => l.Room === room && l.Kind === kind && !l.isReversal && !l.isReversed && l.Night >= ctx.businessDate); return String(line?.Qty ?? 0); };
  const nowIn = (room) => ({ room, breakfast: ahead.filter((n) => n.Room === room).every((n) => n.Breakfast) ? 'yes' : 'no', extraBeds: countOf(room, 'ExtraBed'), extraBreakfasts: countOf(room, 'ExtraBreakfast') });
  const form = useForm({
    initial: { ...nowIn(rooms[0]?.id), which: 'all', nights: [], ...noApproval },
    check: (v) => ({ ...checkNights(v), extraBreakfasts: Number(v.extraBreakfasts) > Number(v.extraBeds) && 'There cannot be more extra breakfasts than extra beds.' }),
    submit: async (v) => {
      const [first, second] = plan(v);
      if (!first) { onClose(); return; }
      const agree = { store, ctx, run, staff: lists.staff };
      await runAgreed(agree, first.command, first.input, v, change?.asks, { saved: second ? undefined : said(`${named('Bill', booking.Number)} changed`, 'The earlier charges stay in the record.') });
      if (second) await runAgreed(agree, second.command, second.input, v, change?.asks, { saved: said(`${named('Bill', booking.Number)} changed`, 'The earlier charges stay in the record.') });
      onClose();
    },
  });
  /** Breakfast and extras are two commands. Only what is different is sent. */
  const plan = (v) => {
    const now = nowIn(v.room);
    const base = { booking: booking.id, room: v.room, ...which(v) };
    return [
      v.breakfast !== now.breakfast && { command: setBreakfast, input: { ...base, on: v.breakfast === 'yes' } },
      (v.extraBeds !== now.extraBeds || v.extraBreakfasts !== now.extraBreakfasts) && { command: setExtras, input: { ...base, extraBeds: v.extraBeds || '0', extraBreakfasts: v.extraBreakfasts || '0' } },
    ].filter(Boolean);
  };
  const v = form.values;
  const steps = v.room && (v.which === 'all' || v.nights.length) ? plan(v) : [];
  const change = useChange(store, ctx, steps[0]?.command, steps.length === 1 ? steps[0].input : null, data.lines, lists.staff);
  if (rooms.length === 0) return html`<${NothingAhead} title="Breakfast and extra beds" onClose=${onClose} />`;
  const rate = lists.roomRate.find((r) => r.id === ahead.find((n) => n.Room === v.room)?.Rate) ?? {};
  return html`<${Dialog} open title="Breakfast and extra beds" onClose=${onClose}><${Form} form=${form} submitLabel="Save the change" onCancel=${onClose}><${Stack}>
    ${rooms.length > 1 && html`<${Select} label="Room" required options=${rooms.map((r) => ({ value: r.id, label: r.Code }))} ...${form.field('room')} onValue=${(room) => form.set({ ...nowIn(room), nights: [] })} />`}
    <${NightChoice} form=${form} nights=${ahead.filter((n) => n.Room === v.room)} />
    <${Choice} label="Breakfast in the room price" ...${form.field('breakfast')} options=${[{ value: 'yes', label: 'With breakfast' }, { value: 'no', label: 'Without breakfast' }]} />
    <${Columns} min=${200}><${QuantityInput} label="Extra beds" places=${0} min="0" max="5" buttons hint=${rate.ExtraBed ? `${money(rate.ExtraBed)} each, a night.` : undefined} ...${form.field('extraBeds')} />
      <${QuantityInput} label="Extra breakfasts" places=${0} min="0" max="5" buttons hint=${rate.ExtraBreakfast ? `${money(rate.ExtraBreakfast)} each. For the people in the extra beds.` : undefined} ...${form.field('extraBreakfasts')} /><//>
    <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${Boolean(change?.asks)} />
    ${steps.length === 2 ? html`<p class="hint">Both changes are saved one after the other. The bill then shows the new total.</p>` : html`<${Change} change=${change} />`}
  <//><//><//>`;
}
