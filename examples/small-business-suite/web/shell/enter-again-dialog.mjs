import { html } from './ui.mjs';
import { Button, Facts, Notice, Stack } from './layout.mjs';
import { Dialog } from './dialog.mjs';
import { Loading, useAction, useLoad } from './form.mjs';
import { useSession, session } from './session.mjs';
import { toasts } from './notices.mjs';
import { errorText } from './errors.mjs';
import { money } from './numbers.mjs';
import { showTime } from './dates.mjs';

const OUTCOMES = {
  saved: () => toasts.good('Entered again and saved'),
  waits: () => toasts.info({ title: 'Not saved yet', detail: 'The answer of the server did not come. It is kept on this device and sent by itself. Do not enter it anew.' }),
  refused: () => toasts.info({ title: 'Somebody was first again', detail: 'Nothing was saved. Press "Enter it again" once more to see what changed.' }),
};

function Meanwhile({ entries }) {
  const same = entries.filter((one) => one.sameMoney).length;
  return entries.length > 0 && html`
    ${same > 0 && html`<${Notice} tone="wait" title=${same === 1 ? 'One of these has the same amount' : `${same} of these have the same amount`}>If it is the same money, somebody already entered it. Then take this one out.<//>`}
    <div><p>Entered by others since:</p><ul>${entries.map((one) => html`<li key=${one.id}>${one.line}${one.gone && ' (voided)'}</li>`)}</ul></div>`;
}

const paysWords = ([then, now]) => (now && then && then !== now ? `${now}. When it was made it was ${then}` : now);

/** Shows a refused payment as it was typed, what others wrote on the same account since and what it comes to now, and sends it on one press. */
export function EnterAgainDialog({ item, lines, connection, onClose }) {
  const looked = useLoad(() => connection.lookAgain(item.key, session.ctx), [connection, item.key]);
  const { user } = useSession();
  const { busy, go } = useAction();
  const send = (made) => go(async () => { OUTCOMES[await connection.sendAgainAs(made)](); onClose(); });
  return html`<${Dialog} open title="Enter it again" onClose=${onClose}><${Loading} of=${looked}>${({ value }) => html`<${Stack}>
    <div><p>This stays exactly as it was typed by ${item.user.name}, ${showTime(item.at)}:</p>${lines.map((line, i) => html`<p key=${i}><strong>${line}</strong></p>`)}</div>
    <${Meanwhile} entries=${value.meanwhile} />
    ${value.error
      ? html`<${Notice} tone="bad" live title=${errorText(value.error).title}>${errorText(value.error).detail} Nothing was sent, and the entry is still here. Look at the record first. If the money is not in it yet, take this entry out and type it on its own screen.<//>`
      : html`<${Facts} items=${[...value.says.map((label, i) => [label, money(value.amounts[i])]), paysWords(value.pays) && ['Billing it pays', paysWords(value.pays)]]} />
        ${item.user.id !== user.id && html`<p>It is sent in your name, ${user.name}.</p>`}
        <div class="form-actions"><${Button} main busy=${busy} onClick=${() => send(value)}>Send it like this<//><${Button} onClick=${onClose}>Not now<//></div>`}
  <//>`}<//><//>`;
}
