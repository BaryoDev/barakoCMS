// Taking the money. One way to pay is one line of typing; for several, each is added until nothing is left.
import { html, Button, Choice, Columns, DateInput, Dialog, Form, MoneyInput, Notice, Row, Stack, TextInput, checkMoney, dec, money, sum, useForm, useRef, useState } from '../../../shell/kit.mjs';
import { dueAfter } from '../../inventory/commands/common.mjs';
import { ApprovalFields, approve, isManager, noApproval } from './approve.mjs';
import { chooseWay } from './collect.mjs';
import { above } from './common.mjs';
import { RoomField, TO_ROOM_CHOICE, isCutOff, sellsToRooms } from './room-pick.mjs';
import { creditText } from './sell-parts.mjs';
import { needsApproval } from './ticket.mjs';

const readable = (text) => Boolean(text) && !checkMoney(text, { min: 0 });
const isWholeCard = (text) => text.replace(/\D/g, '').length >= 12;
/** The notes a customer is likely to hand over: the next round amounts above what is left. */
function likelyNotes(left) {
  const next = ['20', '50', '100', '500', '1000'].filter((note) => note !== '20' || left.cmp(20) < 0).map((note) => { const part = left.div(note); return part.floor().add(part.eq(part.floor()) ? 0 : 1).mul(note).toFixed(2); });
  return [...new Set(next)].filter((x) => dec(x).cmp(left) > 0);
}
const blankEntry = { tendered: '', amount: '', reference: '', last4: '', bank: '', chequeNumber: '', booking: '', guest: '' };

/** What the entry being typed comes to: { amount, change, left }. A box left empty means all of what is left, except for cash. */
function worked(method, v, left) {
  if (method?.Kind === 'Cash') {
    const given = readable(v.tendered) ? dec(v.tendered) : dec(0);
    const amount = given.cmp(left) > 0 ? left : given;
    return { amount, change: given.sub(amount), left: left.sub(amount) };
  }
  const amount = readable(v.amount) ? dec(v.amount) : left;
  return { amount, change: dec(0), left: left.sub(amount) };
}

function checkEntry(method, v, left, { account, catalog }) {
  const kind = method?.Kind;
  if (kind === 'Cash') return { tendered: checkMoney(v.tendered, { min: 0 }) || (!above(v.tendered) ? 'Type the cash received, or press Exact.' : '') };
  const amount = v.amount && (checkMoney(v.amount, { min: 0 }) || (!above(v.amount) ? 'Type an amount above zero.' : dec(v.amount).cmp(left) > 0 ? `Only ${money(left)} is left to pay. Only cash can be more.` : ''));
  if (kind === 'OnCredit') {
    const over = account.limit && overBy(account, worked(method, v, left).amount);
    return { amount, method: !account.id ? 'Choose the customer first. Only a named customer can pay later.' : over && catalog.settings.OverCredit !== 'Approve' ? `This is ${money(over)} over the credit limit.` : '' };
  }
  if (kind === 'ToRoom') return { amount, booking: !v.booking && 'Choose the room or the guest.' };
  if (kind === 'Card') return { amount, reference: isWholeCard(v.reference) ? 'Never type the whole card number here. Type the approval code on the slip.' : '', last4: /^\d{4}$/.test(v.last4.trim()) ? '' : 'Type the last four digits of the card.' };
  return { amount, reference: method?.NeedsReference && !v.reference.trim() && 'Type the reference number.', chequeNumber: kind === 'Cheque' && !v.chequeNumber.trim() && 'Type the cheque number.' };
}

/** What the owner or a supervisor has to agree to: all of it while the customer has no limit, else what goes over it. */
function overBy({ id, room }, amount) {
  if (!id) return null;
  const over = room ? amount.sub(room) : amount;
  return above(over) ? over : null;
}

function toPayment(method, v, { amount }) {
  const base = { method: method.id, amount: amount.toFixed(2) };
  if (method.Kind === 'Cash') return { ...base, tendered: v.tendered };
  if (method.Kind === 'ToRoom') return { ...base, booking: v.booking, reference: v.guest };
  if (method.Kind === 'Cheque') return { ...base, bank: v.bank.trim(), chequeNumber: v.chequeNumber.trim() };
  return { ...base, reference: v.reference.trim(), ...(method.Kind === 'Card' && { note: `Card ending ${v.last4.trim()}` }) };
}

/** When the customer has to pay: after their own days, or else after those of the shop. */
export const dueFor = ({ ctx, account, catalog }) => dueAfter(ctx, account.days ?? catalog.settings.CreditDays);

/** The ways to pay that can still be used. One sale goes to one room, and an unreachable server cannot say who is staying. */
function waysToPay({ store, ctx, catalog, rooms }, paid) {
  const own = catalog.methods.filter((m) => m.Kind !== 'FromDeposit');
  const mayCharge = rooms && sellsToRooms(store, ctx) && !isCutOff(store) && !paid.some((p) => p.method === TO_ROOM_CHOICE.id);
  return mayCharge ? [...own, TO_ROOM_CHOICE] : own;
}

const creditNote = ({ limit }, amount) => (limit ? { action: 'Sold over the credit limit', detail: `${amount} over the limit of ${money(limit)}` } : { action: 'Sold on account without a credit limit', detail: `${amount} on account` });

export function PayDialog(props) {
  const { store, ctx, staff, ticket, catalog, sums, account, rooms = true, title = 'Take payment', back = 'Back to the sale', submitLabel = 'Finish the sale', onFinish, onCustomer, onClose } = props;
  const [paid, setPaid] = useState([]);
  const methods = waysToPay({ store, ctx, catalog, rooms }, paid);
  const cash = methods.find((m) => m.Kind === 'Cash') ?? methods[0];
  const total = dec(sums.value?.totals.total ?? 0);
  const left = total.sub(sum(paid.map((p) => p.amount)));
  const cashBox = useRef(null);
  const asks = !isManager(ctx) && needsApproval(ticket, sums.value?.cut);
  const nameOf = (id) => [...methods, TO_ROOM_CHOICE].find((m) => m.id === id)?.Name ?? '';
  const form = useForm({
    initial: { method: cash?.id ?? '', ...blankEntry, dueDate: null, ...noApproval },
    after: 'keep',
    check: (v) => checkEntry(methods.find((m) => m.id === v.method), v, left, { account, catalog }),
    submit: async (v) => {
      const method = methods.find((m) => m.id === v.method);
      const entry = worked(method, v, left);
      const next = [...paid, toPayment(method, v, entry)];
      if (above(entry.left)) {
        setPaid(next);
        form.set({ ...blankEntry, method: method.Kind === 'Cash' ? methods.find((m) => m.Kind !== 'Cash')?.id : cash?.id });
        return;
      }
      await onFinish(next, await terms(v, method, entry));
    },
  });
  const terms = async (v, { Kind }, entry) => {
    const over = Kind === 'OnCredit' ? overBy(account, entry.amount) : null;
    const { approvedBy, as } = over || asks ? await approve(v, { store, ctx, staff }) : {};
    return {
      approvedBy, as, dueDate: Kind === 'OnCredit' ? v.dueDate ?? dueFor({ ctx, account, catalog }) : undefined,
      log: over ? [{ ...creditNote(account, money(over, { currency: true })), subject: account.name, approved: 'Credit' }] : [],
    };
  };
  const v = form.values;
  const method = methods.find((m) => m.id === v.method);
  const now = worked(method, v, left);
  const partly = above(now.left) && above(now.amount);
  const exact = () => { form.set({ tendered: left.toFixed(2) }); cashBox.current?.focus(); };
  if (total.isZero()) return html`<${Free} ...${{ onFinish, onClose }} />`;
  return html`<${Dialog} open title=${title} onClose=${onClose}><${Form} form=${form} big submitLabel=${partly ? `Add ${money(now.amount)}, then pay the rest` : submitLabel} onCancel=${onClose} cancelLabel=${back}><${Stack}>
    <div><span class="hint">${paid.length ? 'Left to pay' : 'To pay'}</span><strong style=${{ display: 'block', fontSize: '2.75rem', lineHeight: 1.05, fontVariantNumeric: 'tabular-nums' }}>${money(left)}</strong></div>
    ${paid.length > 0 && html`<ul aria-label="Paid so far" style=${{ listStyle: 'none', margin: 0, padding: 0 }}>${paid.map((p, i) => html`<li key=${i} style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', borderBottom: '1px solid var(--line)' }}>
      <span>${nameOf(p.method)} <strong>${money(p.amount)}</strong></span><${Button} quiet icon="close" aria-label=${`Take off ${nameOf(p.method)} ${money(p.amount)}`} onClick=${() => setPaid(paid.filter((_, n) => n !== i))} /></li>`)}</ul>`}
    <${Choice} label="Paid by" options=${methods.map((m) => ({ value: m.id, label: m.Name }))} hint=${rooms && sellsToRooms(store, ctx) && isCutOff(store) ? 'A room can be charged only with internet.' : undefined} ...${form.field('method')} onValue=${chooseWay(form)} />
    ${method?.Kind === 'Cash' ? html`<div><${MoneyInput} key=${paid.length} label="Cash received" big autoFocus inputRef=${cashBox} min="0" ...${form.field('tendered')} form=${undefined} />
      <div style=${{ marginTop: 'var(--gap)' }}><${Row}><${Button} hotkey="F8" onClick=${exact}>Exact<//>${likelyNotes(left).map((x) => html`<${Button} key=${x} onClick=${() => { form.set({ tendered: x }); cashBox.current?.focus(); }}>${money(x).replace('.00', '')}<//>`)}<//></div></div>`
      : html`<${OtherMeans} ...${{ store, ctx, staff, form, method, left, account, catalog, onCustomer, asks, amount: now.amount }} />`}
    ${asks && html`<${Notice} tone="wait" title="The lower price needs an approval">${money(sums.value.cut, { currency: true })} is taken off this sale. A supervisor has to agree.<//><${ApprovalFields} ...${{ store, ctx, staff, form }} />`}
    ${method?.Kind === 'Cash' && above(v.tendered) && html`<div role="status" style=${{ background: 'var(--sunk)', borderRadius: 'var(--radius)', padding: '12px 16px' }}><span class="hint">${partly ? 'Still to pay after this' : 'Change'}</span>
      <strong style=${{ display: 'block', fontSize: '2.5rem', lineHeight: 1.05, fontVariantNumeric: 'tabular-nums' }}>${money(partly ? now.left : now.change)}</strong></div>`}
  <//><//><//>`;
}

function OtherMeans({ store, ctx, staff, form, method, left, account, catalog, amount, asks, onCustomer }) {
  const kind = method?.Kind;
  const over = kind === 'OnCredit' ? overBy(account, amount) : null;
  const label = { Card: 'Approval code on the slip', EWallet: 'Reference number', BankTransfer: 'Reference number' }[kind];
  return html`<${Stack}>
    ${kind === 'OnCredit' && (account.id ? html`<${Notice} tone="info" title=${account.name}>${creditText(account)} No money is received now.<//>` : html`<${Notice} tone="wait" title="Who will pay later?" action=${html`<${Button} onClick=${onCustomer}>Choose the customer<//>`}>Only a named customer can buy on account.<//>`)}
    ${kind === 'ToRoom' && html`<${RoomField} ...${{ store, ctx, form }} />`}
    <${MoneyInput} label="Amount" hint=${`Leave it empty for all of ${money(left)}.`} min="0" ...${form.field('amount')} />
    ${label && html`<${Columns} min=${170}><${TextInput} label=${label} required=${Boolean(method.NeedsReference) || kind === 'Card'} autoFocus autoComplete="off" ...${form.field('reference')} />
      ${kind === 'Card' && html`<${TextInput} label="Last four digits" required autoComplete="off" placeholder="1234" ...${form.field('last4')} />`}<//>`}
    ${kind === 'Cheque' && html`<${Columns} min=${170}><${TextInput} label="Bank" ...${form.field('bank')} /><${TextInput} label="Cheque number" required ...${form.field('chequeNumber')} /><//>`}
    ${kind === 'OnCredit' && account.id && html`<${DateInput} label="To be paid by" required min=${ctx.businessDate} ...${form.field('dueDate')} value=${form.values.dueDate ?? dueFor({ ctx, account, catalog })} />`}
    ${over && html`<${Notice} tone="wait" title=${account.limit ? `${money(over, { currency: true })} over the credit limit` : `${account.name} has no credit limit yet`}>The owner or a supervisor has to agree.<//>${!asks && html`<${ApprovalFields} ...${{ store, ctx, staff, form }} />`}`}
  <//>`;
}

function Free({ onFinish, onClose }) {
  const form = useForm({ submit: () => onFinish([]) });
  return html`<${Dialog} open size="small" title="Nothing to pay" onClose=${onClose}><${Form} form=${form} submitLabel="Finish the sale" onCancel=${onClose}><p>This sale comes to zero. The goods leave the shop and nothing is received.</p><//><//>`;
}
