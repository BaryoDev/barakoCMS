import { html, useEffect, useState } from './ui.mjs';
import { Button } from './layout.mjs';
import { askConfirm } from './dialog.mjs';
import { PrintSheet } from './print.mjs';
import { showTime } from './dates.mjs';

const BECOMES = {
  refused: 'It uses something from this one, so the server will refuse it. Then take it out and type it again as well.',
  waits: 'It goes on waiting, behind another entry that is not accepted.',
  sent: 'It is sent by itself once this one is out.',
};

/** Asks before an entry is taken out, and answers { reason } or false. */
export function askTakeOut(connection, item) {
  const behind = connection.behindOf(item.key);
  return askConfirm({
    title: `Take out: ${item.title}?`, confirmLabel: 'Take it out', danger: true, reason: 'Why is it taken out?',
    body: 'It will not be sent. What was typed can still be read and printed here, under "Taken out on this device", with your name and reason, so that it can be typed again.',
    children: html`
      ${connection.hasIdNumbers(item.steps) && html`<p><strong>ID numbers and birth dates are not kept.</strong> Write them down first if you need them.</p>`}
      ${behind.length > 0 && html`<p>${behind.length === 1 ? 'One later entry waits' : `${behind.length} later entries wait`} behind it:</p>
        <ul>${behind.map((one) => html`<li key=${one.key}>${one.title}, ${one.user.name}, ${showTime(one.at)}. ${BECOMES[one.becomes]}</li>`)}</ul>`}
      ${connection.status().others > 0 && html`<p>Somebody else has entries waiting on this device too. They may build on this one.</p>`}`,
  });
}

/** What was typed, on paper. linesOf leaves ID numbers off it. */
export function EntryPaper({ entry, connection, onClose }) {
  const [lines, setLines] = useState(null);
  useEffect(() => { connection.linesOf(entry.steps, { onPaper: true }).then(setLines); }, [entry.key]);
  return lines && html`<${PrintSheet} open name="refused-entry" title="Entry that was not saved" number=${entry.title} onClose=${onClose}>
    <p>Typed by ${entry.user.name}, ${showTime(entry.at)}. It is not in the records until it is typed again.</p>
    ${lines.map((line, i) => html`<p key=${i}>${line}</p>`)}
    ${connection.hasIdNumbers(entry.steps) && html`<p>ID numbers and birth dates are left off this paper.</p>`}
  <//>`;
}

/** The entries that were taken out on this device. changed: anything that is new when there may be more of them. */
export function TakenOut({ connection, changed }) {
  const [entries, setEntries] = useState([]);
  const [paper, setPaper] = useState(null);
  useEffect(() => { connection.takenOut?.().then(setEntries, () => {}); }, [connection, changed]);
  return entries.length > 0 && html`<details class="taken-out"><summary>Taken out on this device: ${entries.length}</summary>
    <p>These were not saved. Type again what is still needed.</p>
    <ul class="queue">${entries.map((entry) => html`<li key=${entry.key}>
      <div class="queue-head"><strong>${entry.title}</strong><${Button} icon="print" onClick=${() => setPaper(entry)}>Print<//></div>
      <small>${entry.user.name}, ${showTime(entry.at)}. Taken out by ${entry.discardedBy.name}, ${showTime(entry.discardedAt)}: ${entry.note}</small>
      ${entry.lines.map((line, i) => html`<p key=${i}>${line}</p>`)}
    </li>`)}</ul>
    ${paper && html`<${EntryPaper} entry=${paper} connection=${connection} onClose=${() => setPaper(null)} />`}
  </details>`;
}
