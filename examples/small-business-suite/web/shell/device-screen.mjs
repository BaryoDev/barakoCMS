import { html, useState, useEffect } from './ui.mjs';
import { Screen, Panel, Facts, Notice, StatusTag, Button } from './layout.mjs';
import { ThemeChoice } from './app-shell.mjs';
import { ConfirmDialog } from './dialog.mjs';
import { storage } from './storage.mjs';
import { framed } from './device.mjs';
import { offlineState, listsState, onOffline } from './offline.mjs';
import { toasts } from './notices.mjs';

/** Parts whose files did not load: { id, why }. Filled in by app.mjs before anything is drawn. */
export const failedParts = [];

const OFFLINE = {
  off: ['neutral', 'Not from this address'],
  getting: ['wait', 'Being copied to this device'],
  kept: ['good', 'Yes, opens without internet'],
  'not-kept': ['wait', 'Not yet. Open the suite again when the internet is good'],
};
const tag = ([tone, words]) => html`<${StatusTag} tone=${tone}>${words}<//>`;

export function DeviceScreen() {
  const [offline, setOffline] = useState(offlineState());
  const [lists, setLists] = useState(listsState());
  const [asking, setAsking] = useState(false);
  useEffect(() => {
    const read = () => { setOffline(offlineState()); setLists(listsState()); };
    read();
    return onOffline(read);
  }, []);
  const kept = () => storage.keys('draft:');
  const clear = () => {
    const count = kept().length;
    kept().forEach((key) => storage.remove(key));
    setAsking(false);
    toasts.good(`${count} unfinished ${count === 1 ? 'form' : 'forms'} cleared from this device`);
  };
  return html`<${Screen} title="This device" sub="What this tablet or computer can do, and how it looks.">
    ${failedParts.length > 0 && html`<${Notice} tone="wait" title=${`Not opened: ${failedParts.map((p) => p.id).join(', ')}`}>
      These parts are not installed or did not open. The rest works.
      <details><summary>For the person who looks after the suite</summary><ul>${failedParts.map((p) => html`<li key=${p.id}>${p.id}: ${p.why}</li>`)}</ul></details><//>`}
    <${Panel} title="Working here">
      <${Facts} items=${[
        ['Works without internet', tag(OFFLINE[offline])],
        ...(lists === 'off' ? [] : [['Prices, rooms and lists', tag(lists === 'here' ? ['good', 'Yes, on this device'] : ['wait', 'Being copied to this device'])]]),
        ['Keeps unfinished typing', tag(storage.lasting ? ['good', 'Yes, on this device'] : ['wait', 'Only until this page closes'])],
        ['Printing', tag(framed() ? ['wait', 'Preview and copy only'] : ['good', 'Yes'])],
      ]} />
    <//>
    <${Panel} title="Look"><${ThemeChoice} /><//>
    <${Panel} title="Unfinished forms">
      <p>A form you leave halfway is kept here, for you and this business, for 14 days or until you sign out.</p>
      <div><${Button} danger icon="trash" disabled=${kept().length === 0} onClick=${() => setAsking(true)}>Clear unfinished forms<//></div>
    <//>
    <${ConfirmDialog} open=${asking} danger title="Clear all unfinished forms?" body="What was typed but not saved is lost, for every person who uses this device. Saved entries are not touched."
      confirmLabel="Clear them" onConfirm=${clear} onClose=${() => setAsking(false)} />
  <//>`;
}
