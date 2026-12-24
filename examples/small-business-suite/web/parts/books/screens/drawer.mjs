import { html, Select } from '../../../shell/kit.mjs';
import { DrawerChoice, NoShift } from '../../hotel/screens/drawer.mjs';
import { CODES } from '../chart.mjs';

export { DrawerChoice, useShift } from '../../hotel/screens/drawer.mjs';

const IN_A_DRAWER = [CODES.cash, CODES.chequesOnHand];

/** Money can be received only into a drawer: the own one, or one that an owner or supervisor chose. */
export function DrawerNeeded({ store, drawer, navigate }) {
  if (drawer.loading || drawer.shift) return null;
  return html`<${NoShift} drawer=${drawer} navigate=${() => navigate(store.definition('booking') ? 'hotel-shift' : 'pos-shift')}>Money can be received only while your shift is open, so that it counts in your drawer.<//>`;
}

/** Cash paid out counts in a drawer only while there is one. An office without shifts pays from its cash box and is asked nothing. */
export function OutOfDrawer({ drawer, from }) {
  if (drawer.loading || drawer.error || drawer.open.length === 0 || !IN_A_DRAWER.includes(from)) return null;
  if (drawer.shift) return html`<${DrawerChoice} drawer=${drawer} label="From which drawer?" />`;
  if (drawer.drawers.length === 0) return html`<p class="hint">You have no open shift, so this does not count in any drawer.</p>`;
  const choices = [{ value: '', label: 'No drawer' }, ...drawer.drawers.map(({ id, name }) => ({ value: id, label: name }))];
  return html`<${Select} label="From which drawer?" options=${choices} value="" onValue=${drawer.choose} hint="You have no open shift. Choose a drawer if the money comes out of one." />`;
}
