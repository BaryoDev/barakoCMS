import { html, Notice, Button, useAction, useLoad, money, sum, today as todayInManila } from '../../../shell/kit.mjs';
import { addCharge } from '../commands.mjs';
import { CommandError } from '../../../engine/errors.mjs';
import { said, billOf } from './common.mjs';
import { priceOf } from './price.mjs';

const clock = (now) => new Date(now).toLocaleTimeString('en-GB', { timeZone: 'Asia/Manila', hour: '2-digit', minute: '2-digit' });

/** Offers the charge for leaving late, priced by the rule in Setup. The clerk decides. */
export function LateCharge({ store, ctx, run, data, lists }) {
  const act = useAction();
  const { booking, lines } = data;
  const house = lists.business[0];
  const has = lines.some((l) => l.Kind === 'LateCheckOut' && !l.isReversal && !l.isReversed);
  const isLate = house?.CheckOutTime && house.LateRate && !has && booking.Departure === ctx.businessDate && (todayInManila() > booking.Departure || clock(ctx.now) > house.CheckOutTime);
  const input = { booking: booking.id, kind: 'LateCheckOut' };
  const { value, loading, error } = useLoad(async () => (isLate ? sum((await priceOf(store, addCharge, input, ctx)).map((l) => l.LineTotal)) : null), [store, booking.id, isLate]);
  const title = `Check-out was at ${house?.CheckOutTime}. It is now ${clock(ctx.now)}.`;
  if (isLate && !loading && error instanceof CommandError) return html`<${Notice} tone="info" title=${title}>${error.message}<//>`;
  if (!isLate || !value) return null;
  const add = () => act.go(() => run(addCharge, input, { saved: said('Late check-out added', `${money(value, { currency: true })} on ${billOf(booking)}.`) }));
  return html`<${Notice} tone="info" title=${title} action=${html`<${Button} busy=${act.busy} onClick=${add}>Charge ${money(value)}<//>`}>The house rule asks ${money(value, { currency: true })} for leaving late. Charge it, or leave it out.<//>`;
}
