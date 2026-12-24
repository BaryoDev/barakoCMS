import { html, useEffect, useState } from './ui.mjs';
import { Notice } from './layout.mjs';

/** Shown before a shift is closed. No device can know what another one still holds, so the person has to look. */
export function OtherDevices({ store }) {
  const real = typeof store.queue === 'function';
  const [others, setOthers] = useState(real ? store.status.others : 0);
  useEffect(() => (real ? store.on('queue', () => setOthers(store.status.others)) : undefined), [store]);
  if (!real) return null;
  return html`<${Notice} tone="wait" title=${others > 0 ? `Somebody else has ${others} ${others === 1 ? 'entry' : 'entries'} waiting on this device` : 'Look at the other phones and tills first'}>
    ${others > 0 ? 'Have them sign in here and wait until everything is sent. ' : ''}Every device that took money in this shift must show Connected, with nothing waiting. What one of them still holds is not in these figures, and has to be entered in another shift after you close.<//>`;
}
