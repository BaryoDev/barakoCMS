import { html, Button, Dialog, Empty, Form, Notice, Row, Stack, TextInput, money, showDate, showTime, useForm } from '../../../shell/kit.mjs';
import { dropNoted, parkNoted } from './noted.mjs';
import { useAsking, withApproval } from './approve.mjs';
import { plural } from './common.mjs';
import { loweredLog, toInput } from './ticket.mjs';

export function HoldDialog({ run, me, ticket, account, sums, onHeld, onClose }) {
  const form = useForm({
    initial: { label: ticket.label || account.name || '' },
    submit: async (v) => {
      await run(parkNoted, { ...toInput(ticket, me?.id), ticket: ticket.ticket || undefined, label: v.label.trim(), by: me?.id, log: loweredLog(ticket) }, { saved: { title: `On hold: ${v.label.trim()}`, detail: 'Press On hold to take it up again.' } });
      onHeld();
    },
  });
  return html`<${Dialog} open size="small" title="Hold this sale" onClose=${onClose}><${Form} form=${form} submitLabel="Hold the sale" onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    <p>${plural(ticket.lines.length, 'line')}, ${money(sums.value?.totals.total ?? 0, { currency: true })}. The prices stay as they are now.</p>
    <${TextInput} label="Name to find it by" required autoFocus placeholder="Lady with the red bag" ...${form.field('label')} />
  <//><//><//>`;
}

const row = { display: 'flex', flexWrap: 'wrap', justifyContent: 'space-between', alignItems: 'center', gap: 'var(--gap) calc(var(--gap) * 2)', padding: '12px 0', borderBottom: '1px solid var(--line)' };

export function HeldDialog({ store, ctx, run, staff, me, rows, ticket, onTake, onClose }) {
  const [askBox, ask] = useAsking({ store, ctx, staff });
  const busy = ticket.lines.length > 0;
  const drop = (sale) => ask({
    title: `Drop ${sale.Label}?`, submitLabel: 'Drop it', body: 'The goods were not sold. The entry stays in the sales list as dropped.',
    onYes: ({ reason, approvedBy, as }) => run(withApproval(dropNoted, as), { ticket: sale.id, reason, by: me?.id, log: { action: 'Held sale dropped', subject: `Held sale ${sale.Label}`, reason, approvedBy, detail: money(sale.Basket?.total ?? 0, { currency: true }) } }, { saved: { title: `${sale.Label} dropped`, detail: 'The reason is kept.' } }),
  });
  return html`<${Dialog} open title="Sales on hold" onClose=${onClose}><${Stack} tight>
    ${busy && rows.length > 0 && html`<${Notice} tone="wait" title="Finish the sale on the screen first">Pay it, hold it or cancel it. Then take up another one.<//>`}
    ${rows.length === 0 ? html`<${Empty} title="Nothing is on hold" body="Press Hold during a sale to put it aside and serve the next customer." />`
      : html`<ul aria-label="Sales on hold" style=${{ listStyle: 'none', margin: 0, padding: 0 }}>${rows.map((sale) => html`<li key=${sale.id} style=${row}>
        <span><strong>${sale.Label}</strong><br /><span class="hint">${showDate(sale.BusinessDate, 'short')}, ${showTime(sale.OpenedAt, 'time')}. ${plural(sale.Basket?.lines?.length ?? 0, 'line')}, ${money(sale.Basket?.total ?? 0)}</span></span>
        <${Row}><${Button} disabled=${busy} onClick=${() => onTake(sale)}>Take up<//><${Button} quiet icon="trash" aria-label=${`Drop ${sale.Label}`} onClick=${() => drop(sale)}>Drop<//><//></li>`)}</ul>`}
    ${askBox}
  <//><//>`;
}
