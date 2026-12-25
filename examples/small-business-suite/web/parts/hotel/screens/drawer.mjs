import { html, Button, Notice, Row, Select, Stack, useEffect, useLoad, useState } from '../../../shell/kit.mjs';
import { CLOSED_SHIFT, stillIn } from '../../../engine/still-in.mjs';
import { ownShifts } from '../../shared/own-shift.mjs';
import { flat, isManager, useRows } from './common.mjs';

// The drawer of somebody else that an owner or supervisor chose by name, kept only while the page is open.
const chosen = new Map();
const keyOf = (ctx) => `${ctx.tenant.id}|${ctx.user.id}`;

function useOpenShifts(store) {
  const { value, loading, error } = useLoad(async () => (await stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT })).map(flat), [store]);
  return { rows: value ?? [], loading: loading && value === null, error };
}

/**
 * The shift that money goes into: the own one of whoever is signed in, or one that an owner or supervisor chose by name. Never just any
 * that is open, because its cashier would answer for cash they never saw. Every screen is told of it through ctx.
 */
export function useShift(store, ctx) {
  const [open, staff] = [useOpenShifts(store), useRows(store, 'staff')];
  const [, redraw] = useState(0);
  const loading = open.loading || staff.loading;
  const error = open.error || staff.error;
  const me = staff.rows.find((p) => p.UserId && p.UserId === ctx.user.id);
  const { own, late } = ownShifts(open.rows, me?.id);
  const mayChoose = isManager(ctx);
  const shift = (mayChoose && open.rows.find((s) => s.id === chosen.get(keyOf(ctx)))) || own;
  const tell = (next) => ctx.update({ shift: next?.id ?? null, businessDate: next?.BusinessDate ?? null });
  useEffect(() => { if (!loading && !error && (shift?.id ?? null) !== (ctx.shift ?? null)) tell(shift); }, [loading, error, shift?.id, ctx.shift]);
  const choose = (id) => {
    if (id && id !== own?.id) chosen.set(keyOf(ctx), id); else chosen.delete(keyOf(ctx));
    tell(open.rows.find((s) => s.id === id) ?? own);
    redraw((n) => n + 1);
  };
  const nameOf = (s) => (s.id === own?.id ? `${s.Drawer}, your own` : `${s.Drawer}, ${staff.rows.find((p) => p.id === s.Cashier)?.Name ?? 'no name'}`);
  const drawers = [...open.rows].sort((a, b) => (b.id === own?.id) - (a.id === own?.id)).map((s) => ({ id: s.id, name: nameOf(s) }));
  return { shift, own, late, me: me ?? null, staff: staff.rows, open: open.rows, drawers: mayChoose ? drawers : [], choose, loading, error, holds: store.can('create', 'shift') };
}

/** Whoever keeps the books never holds a drawer, so nothing is asked of them that they could not save. */
const NotYours = () => html`<${Notice} title="A cashier records payments">Money from a guest or customer is recorded in a shift, also a cheque, a card or a bank transfer. A cashier with an open shift, a supervisor or the owner does it. Tell them the amount and the reference number.<//>`;

/** `drawer.holds` is false for a role that may never open a shift. */
export function NoShift({ drawer, navigate, children = 'Money can be taken only in a shift, so that each drawer can be counted.' }) {
  if (!drawer.holds) return html`<${NotYours} />`;
  return html`<${Notice} tone="wait" title="You have no open shift" action=${html`<${Button} onClick=${() => navigate('hotel-shift')}>Open a shift<//>`}>${children}
    ${drawer.drawers.length > 0 && html`<${Stack} tight><span>Or take it into the drawer of somebody who works now:</span><${Row}>${drawer.drawers.map((d) => html`<${Button} key=${d.id} onClick=${() => drawer.choose(d.id)}>${d.name}<//>`)}<//><//>`}<//>`;
}

/** Only for an owner or supervisor when there is something to choose, or when the drawer is not their own. */
export function DrawerChoice({ drawer, label = 'Into which drawer?' }) {
  const { drawers, shift, own, choose } = drawer;
  if (!shift || (drawers.length < 2 && shift.id === own?.id) || drawers.length === 0) return null;
  return html`<${Select} label=${label} required options=${drawers.map((d) => ({ value: d.id, label: d.name }))} value=${shift.id} onValue=${choose} hint=${shift.id === own?.id ? undefined : 'It is counted in the shift of this person. Tell them.'} />`;
}
