import { html, useEffect, useState, Button, Notice, StatusTag, dec, showDate, today } from '../../../shell/kit.mjs';
import { LocalStore } from '../../../engine/local-store.mjs';
import { mayOpen } from '../../../shell/registry.mjs';
import { DrawerChoice, NoShift, useShift } from '../../hotel/screens/drawer.mjs';

export { NO_NUMBER, named } from '../../hotel/screens/common.mjs';
/** Inside a sentence. */
export const theOne = (what, number) => (number ? `${what} ${number}` : `the new ${what}`);

export { above, below, inUse, plural, said, useLists, METHOD_KINDS, PAYMENT_KINDS, DISCOUNT_KINDS } from '../../hotel/screens/common.mjs';

export const SELLERS = ['Cashier', 'Front desk', 'Supervisor'];
export const READERS = [...SELLERS, 'Bookkeeper'];
export const MANAGERS = ['Supervisor', 'Bookkeeper'];
/** Who sees the figures of the whole shop, its cost and its profit. Anybody else sees their own money. */
export const seesShop = (user) => mayOpen({ roles: MANAGERS }, user?.roles?.length ? user.roles : user?.role);

export const flat = (entry) => ({ ...entry.data, id: entry.id, state: entry.state, createdAt: entry.createdAt, createdBy: entry.createdBy, pending: entry.pending === true });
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

/** The drawer this person sells from: their own, or one that an owner or supervisor chose by name. Money needs one; looking does not. */
export const useTill = useShift;

/** Why nothing can be sold or received now, with the way out, or a word about a shift of somebody else or of an earlier day. */
export function ShiftNotice({ till, navigate, what = 'The till sells only while your shift is open.' }) {
  if (till.loading) return null;
  if (!till.shift) return html`<${NoShift} drawer=${till} navigate=${() => navigate('pos-shift')}>${what}<//>`;
  if (till.shift.id !== till.own?.id) return html`<${DrawerChoice} drawer=${till} label="Whose drawer do you work in?" />`;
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
