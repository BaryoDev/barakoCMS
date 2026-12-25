import { html, Select } from '../../../shell/kit.mjs';
import { DrawerChoice, NoShift } from '../../hotel/screens/drawer.mjs';
import { findScreen, mayOpen, visibleParts } from '../../../shell/registry.mjs';
import { isInDrawer } from '../commands.mjs';

export { DrawerChoice, useShift } from '../../hotel/screens/drawer.mjs';

const SHIFT_SCREENS = ['hotel-shift', 'pos-shift'];

/** Where this person opens a shift: a screen on their menu, or else one that is open to their role. The front desk has the one of the hotel and a cashier the one of the till. */
export function shiftScreen(ctx) {
  const roles = ctx.user.roles ?? ctx.user.role;
  const onMenu = visibleParts(roles, ctx.tenant?.parts).flatMap((part) => part.screens).map((screen) => screen.route);
  return SHIFT_SCREENS.find((route) => onMenu.includes(route)) ?? SHIFT_SCREENS.find((route) => findScreen(route) && mayOpen(findScreen(route), roles));
}

/** Money can be received only into a drawer: the own one, or one that an owner or supervisor chose. */
export function DrawerNeeded({ ctx, drawer, navigate }) {
  if (drawer.loading || drawer.shift) return null;
  return html`<${NoShift} drawer=${drawer} navigate=${() => navigate(shiftScreen(ctx))}>Money can be received only while your shift is open, so that it counts in your drawer.<//>`;
}

/** Cash paid out counts in a drawer only while there is one. An office without shifts pays from its cash box and is asked nothing. */
export function OutOfDrawer({ drawer, from }) {
  if (drawer.loading || drawer.error || drawer.open.length === 0 || !isInDrawer(from)) return null;
  if (drawer.shift) return html`<${DrawerChoice} drawer=${drawer} label="From which drawer?" />`;
  if (drawer.drawers.length === 0) return html`<p class="hint">You have no open shift, so this does not count in any drawer.</p>`;
  const choices = [{ value: '', label: 'No drawer' }, ...drawer.drawers.map(({ id, name }) => ({ value: id, label: name }))];
  return html`<${Select} label="From which drawer?" options=${choices} value="" onValue=${drawer.choose} hint="You have no open shift. Choose a drawer if the money comes out of one." />`;
}
