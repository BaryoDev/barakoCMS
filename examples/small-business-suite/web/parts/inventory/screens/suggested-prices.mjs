import { html, Button, Panel, Row, Stack, money, showDate, useAction, useLoad, useToast } from '../../../shell/kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { declinePrice, setPrice } from '../commands.mjs';
import { openSuggestions } from '../reports.mjs';
import { percent } from './price-dialog.mjs';

/** Prices somebody suggested, of one item or of all. Those who may set a price accept or decline them here; the others see that they are waiting. */
export function SuggestedPrices({ store, ctx, run, item }) {
  const read = useLoad(() => openSuggestions(store, { item }), [store, item]);
  const { busy, go } = useAction();
  const toast = useToast();
  const rows = read.value?.rows ?? [];
  if (rows.length === 0) return null;
  const mayAnswer = store.can('create', 'itemPrice') && store.can('transition', 'priceSuggestion', 'Accept');
  const me = async () => (await staffOf(store, ctx))?.id;
  const accept = (row) => () => go(async () => {
    const { result } = await run(setPrice, { suggestion: row.id, staff: await me() });
    await store.update(result.update.id, result.update.data);
    toast.good({ title: `${row.name} now costs ${money(result.price, { currency: true })} for one ${row.unit}` });
  });
  const decline = (row) => () => go(async () => {
    await run(declinePrice, { suggestion: row.id, staff: await me() });
    toast.good({ title: `The price of ${row.name} stays as it is` });
  });
  return html`<${Panel} title="Suggested prices"><${Stack}>
    ${rows.map((row) => html`<${Stack} tight key=${row.id}>
      <p><strong>${row.name}</strong>, one ${row.unit}: <strong>${money(row.price, { currency: true })}</strong>, mark-up ${percent(row.markup)}. ${row.priceNow ? `The price now is ${money(row.priceNow, { currency: true })}.` : 'It has no price yet.'}</p>
      <p class="hint">${[row.staff ? `${row.staff}, ${showDate(row.date)}` : showDate(row.date), row.reason].filter(Boolean).join('. ')}</p>
      ${mayAnswer ? html`<${Row}><${Button} disabled=${busy} onClick=${accept(row)}>Use this price<span class="unseen"> for ${row.name}</span><//><${Button} quiet disabled=${busy} onClick=${decline(row)}>Decline<span class="unseen"> the price of ${row.name}</span><//><//>`
        : html`<p class="hint">Waiting for the owner or a supervisor.</p>`}
    <//>`)}
  <//><//>`;
}
