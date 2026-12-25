// One payment for more sales than a save holds. It is taken in several saves, the oldest sales first, each complete in itself with its own payment entries,
// and the person who pays hears one amount. Fewer steps for each sale are not possible: a void, a return and the till of an older edition wait for the turn
// of the sale alone, so a turn on the customer would let them in between (see RACES.md).
import { CommandError } from '../../engine/errors.mjs';
import { ZERO, dec } from '../hotel/commands/common.mjs';

const fixed = (amount) => amount.toFixed(2);
const typed = (value) => dec(String(value).replaceAll(',', ''));

/** Keeps what a payment has saved so far, for as long as its dialog is open. Pressing again after a refusal then goes on with the rest. */
export const newPayment = () => ({ taken: ZERO, paid: [], next: null, left: null });

/** What the saves before this one left to be paid, less what was taken off the list since. */
const stillChosen = (next, { only }) => (next?.only && only ? { only: next.only.filter((key) => only.includes(key)) } : next);

/**
 * Runs a command that knows inParts until the whole amount is taken, and answers { amount, change, left, paid } of all of it. `input` has the amount still
 * to be taken and, for cash, what of the money handed over is left for it.
 * After every save but the last, onPart({ amount, tendered }) is told what is left of both, and has to put that in the place of what was typed. When a save
 * is then refused, what is on the screen is what is not yet taken, `so` says what is, and nothing is taken twice.
 */
export async function takeAll(run, command, input, { so = newPayment(), saved, onPart } = {}) {
  let { amount, tendered } = input;
  const together = (part) => ({
    amount: so.taken.add(part.amount).toNumber(), change: part.change, paid: [...so.paid, ...part.paid], left: part.left ?? so.left.sub(part.amount).toNumber(),
  });
  for (;;) {
    const { result: part } = await run(command, { ...input, ...stillChosen(so.next, input), amount, ...(tendered && { tendered }), inParts: true }, {
      // Nothing is said before all of it is taken.
      saved: (answer) => (answer.result.rest > 0 ? null : saved?.({ ...answer, result: together(answer.result) })),
    }).catch((error) => { throw so.paid.length > 0 && error.field ? new CommandError(error.message) : error; });
    const all = together(part);
    if (!(part.rest > 0)) return all;
    Object.assign(so, { taken: dec(all.amount), paid: all.paid, next: part.next, left: dec(all.left) });
    if (tendered) tendered = fixed(typed(tendered).sub(part.amount));
    amount = fixed(dec(part.rest));
    onPart?.({ amount, ...(tendered && { tendered }) });
  }
}

/** What is saved of a payment that was not finished, in words, or null when nothing is: { title, body }. */
export function savedSoFar(so, php) {
  if (so.paid.length === 0) return null;
  const numbers = so.paid.map((number) => number ?? 'not numbered yet');
  const which = numbers.length === 1 ? numbers[0] : `${numbers[0]} to ${numbers.at(-1)}, ${numbers.length} in all`;
  return { title: `${php(so.taken.toNumber())} of this payment is saved`, body: `It paid the oldest first: ${which}. What you see below is only what is still to be taken. Press Save to take it, or Cancel to leave it owed. What is saved is not taken again.` };
}
