// One change at a time on a bill, a sale or a shift. Two people who press Save together write different entries, so each would find the other's
// missing and both would pass. A turn is an entry the store lets only one save ask for at a time: the second waits a moment for the first, and its
// checks then see what the first one wrote. It is asked for and taken in two steps, because the store looks at the rules of a step before it waits.
// The design, with the rules each content type needs, is in RACES.md.
import { create, transition } from '../hotel/commands/common.mjs';

/**
 * Puts the turns around the steps of one save, which changes these bills or sales and puts money in this shift. `seen` is a Map with, for a bill
 * that was read as a whole, the number of turns before reading (see turnsOf). The store then refuses the save when somebody came in between.
 */
export function inTurn(ctx, { bills = [], shift }, steps, seen = new Map()) {
  // Always in the same order, so that two saves never each hold what the other one waits for.
  const wanted = [...new Set(bills)].filter(Boolean).sort().map((bill) => ({ Bill: bill, After: seen.get(bill) }));
  if (shift) wanted.push({ ...wanted.pop(), Shift: shift });
  const turns = wanted.map((data) => create('turn', ctx.id(), data));
  return [...turns, ...turns.map((turn) => transition(turn.id, 'Take')), ...steps, ...turns.map((turn) => transition(turn.id, 'Done'))];
}

/** How often this bill was changed until now. Read it before anything else. */
export const turnsOf = async (store, bill) => (await store.list('turn', { where: { Bill: bill }, limit: 1 })).total;
