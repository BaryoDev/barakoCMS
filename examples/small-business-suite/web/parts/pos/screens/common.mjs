import { html, useEffect, useLoad, useState, Button, Notice, Row, StatusTag, dec, showDate, today } from '../../../shell/kit.mjs';
import { LocalStore } from '../../../engine/local-store.mjs';

export { above, below, inUse, plural, said, useLists, METHOD_KINDS, PAYMENT_KINDS, DISCOUNT_KINDS } from '../../hotel/screens/common.mjs';

export const SELLERS = ['Cashier', 'Front desk', 'Supervisor'];
export const READERS = [...SELLERS, 'Bookkeeper'];
export const MANAGERS = ['Supervisor', 'Bookkeeper'];

export const flat = (entry) => ({ ...entry.data, id: entry.id, state: entry.state, createdBy: entry.createdBy, pending: entry.pending === true });
export const isPractice = (store) => store instanceof LocalStore;
export const customerName = (c) => (c ? c.Company || [c.FirstName, c.LastName].filter(Boolean).join(' ') : '');
export const staffOf = (staff, user) => staff.find((s) => s.UserId && s.UserId === user.id) ?? null;
/** The VAT inside a sum. A business that is not registered for VAT has nothing to say about it. */
export const vatRows = (v, saysVat) => (saysVat ? [['VAT sales', v.vatable, 'note'], ['VAT', v.vat, 'note'], ['VAT-exempt sales', dec(v.exempt).add(dec(v.zeroRated)), 'note']] : []);
export const withoutVat = (columns, saysVat) => (saysVat ? columns : columns.filter((column) => column.key !== 'vat'));
export const phraseOf = (error) => error?.message ?? String(error);

export const SALE_STATE = {
  Completed: { label: 'Finished', tone: 'good' }, Returned: { label: 'All returned', tone: 'neutral' }, Voided: { label: 'Voided', tone: 'bad' },
  Open: { label: 'On hold', tone: 'wait' }, Cancelled: { label: 'Dropped', tone: 'neutral' },
};
export const stateOf = (sale) => (sale.Kind === 'Return' ? 'Return' : SALE_STATE[sale.state]?.label ?? sale.state);
export function SaleTag({ sale }) {
  if (sale.pending) return html`<${StatusTag} tone="wait">Waiting to be sent<//>`;
  return sale.Kind === 'Return' ? html`<${StatusTag} tone="info">Return<//>` : html`<${StatusTag} tone=${SALE_STATE[sale.state]?.tone}>${stateOf(sale)}<//>`;
}

/** The drawer this person sells from: the one chosen, their own, or the only one that is open. Money needs one; looking does not. */
export function useTill(store, ctx) {
  const read = useLoad(async () => {
    const [shifts, staff] = await Promise.all([store.list('shift', { state: 'Open' }), store.list('staff')]);
    return { open: shifts.map(flat), staff: staff.map(flat) };
  }, [store]);
  const { open = [], staff = [] } = read.value ?? {};
  const me = staffOf(staff, ctx.user);
  const shift = open.find((s) => s.id === ctx.shift) ?? open.find((s) => s.Cashier === me?.id) ?? (open.length === 1 ? open[0] : null);
  useEffect(() => {
    if (read.value && (shift?.id ?? null) !== (ctx.shift ?? null)) ctx.update({ shift: shift?.id ?? null, businessDate: shift?.BusinessDate ?? null });
  }, [read.value, shift?.id, ctx.shift]);
  return { shift, open, staff, me, loading: read.value === null, error: read.error };
}

/** Why nothing can be sold or received now, with the way out, or a word about a shift of an earlier day. */
export function ShiftNotice({ till, ctx, navigate, what = 'The till sells only while a shift is open.' }) {
  if (till.loading) return null;
  if (!till.shift && till.open.length > 1) {
    return html`<${Notice} tone="wait" title="Which drawer do you work from?"><${Row}>${till.open.map((s) => html`<${Button} key=${s.id} onClick=${() => ctx.update({ shift: s.id, businessDate: s.BusinessDate })}>
      ${s.Drawer}, ${till.staff.find((p) => p.id === s.Cashier)?.Name ?? s.Number}<//>`)}<//><//>`;
  }
  if (!till.shift) return html`<${Notice} tone="wait" title="No shift is open" action=${html`<${Button} main onClick=${() => navigate('pos-shift')}>Open a shift<//>`}>${what}<//>`;
  if (till.shift.BusinessDate !== today()) {
    return html`<${Notice} tone="info" title=${`This shift began on ${showDate(till.shift.BusinessDate)}`} action=${html`<${Button} onClick=${() => navigate('pos-shift')}>Go to the shift<//>`}>What you sell still counts for that day. Close the shift and open a new one when the day is over.<//>`;
  }
  return null;
}

/** The entries of this device the server does not have yet. The practice copy sends nothing. */
export function useWaiting(store) {
  const read = () => (typeof store.queue === 'function' ? { online: store.status.online, slow: store.status.slow, items: store.queue() } : { online: true, items: [] });
  const [state, setState] = useState(read);
  useEffect(() => {
    setState(read());
    return typeof store.queue === 'function' ? store.on('queue', () => setState(read())) : undefined;
  }, [store]);
  return state;
}

export const itemsIn = (lines) => lines.reduce((count, { Unit, Qty }) => count.add(Unit === 'kilo' ? dec(Qty).cmp(0) : dec(Qty)), dec(0));
