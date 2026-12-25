// One change at a time on a bill, a sale or a shift. Two people who press Save together write different entries, so each would find the other's
// missing and both would pass. A turn is an entry the store lets only one save ask for at a time: the second waits a moment for the first, and its
// checks then see what the first one wrote. It is asked for and taken in two steps, because the store looks at the rules of a step before it waits.
// The design, with the rules each content type needs, is in RACES.md.
import { STEP_LIMIT, create, fail, transition } from '../hotel/commands/common.mjs';

/** What each turn adds to a save: it is asked for, taken and done. */
export const TURN_STEPS = 3;

/**
 * Puts the turns around the steps of one save, which changes these bills or sales and puts money in or takes it out of these shifts. `seen` is a
 * Map with, for a bill that was read as a whole, the number of turns before reading (see turnsOf). The store then refuses the save when somebody
 * came in between.
 */
export function inTurn(ctx, { bills = [], shifts = [] }, steps, seen = new Map()) {
  // Always bills before shifts and each in the same order, so that two saves never each hold what the other one waits for.
  const wanted = inOrder(bills).map((bill) => ({ Bill: bill, After: seen.get(bill) }));
  const [first, ...others] = inOrder(shifts);
  if (first) wanted.push({ ...wanted.pop(), Shift: first }, ...others.map((shift) => ({ Shift: shift })));
  const turns = wanted.map((data) => create('turn', ctx.id(), data));
  return [...turns, ...turns.map((turn) => transition(turn.id, 'Take')), ...steps, ...turns.map((turn) => transition(turn.id, 'Done'))];
}

const inOrder = (ids) => [...new Set(ids)].filter(Boolean).sort();

/**
 * How often this bill was changed until now, or undefined when only this device answers or something of ours still waits to be sent: then nobody can
 * say, and the server decides by its rules alone. Read it before anything else.
 */
export async function turnsOf(store, bill) {
  const found = await store.list('turn', { where: { Bill: bill }, limit: 1 });
  return found.fromDevice || found[0]?.pending ? undefined : found.total;
}

/** The turn of the books. An entry could otherwise come into a month at the moment it is closed, and be missing from the reports given out for it. */
const BOOKS = 'books';
export const inBooksTurn = (ctx, steps, seen) => inTurn(ctx, { bills: [BOOKS] }, steps, new Map([[BOOKS, seen]]));

/** For a command whose entries are worked out from everything in the books, such as a close: when somebody wrote in them since, it reads again. */
export const onAllBooks = (command) => async (store, input, ctx) => {
  const seen = await turnsOf(store, BOOKS);
  const made = await command(store, input, ctx);
  return { ...made, steps: inBooksTurn(ctx, made.steps, seen) };
};

/** What is put on an account waits for others who buy on the same account, because one limit covers them all. */
export const accountOf = ({ Kind, MethodKind, Customer }) => (MethodKind === 'OnCredit' && Kind !== 'Refund' ? Customer : null);

const DRAWER_MONEY = ['payment', 'supplierPayment', 'cashVoucher', 'bankDeposit', 'projectCost', 'projectEntry'];

/**
 * For a command outside the hotel that puts money in a drawer, takes it out, voids it or closes the shift, or that writes in the books: takes the
 * turns its steps need.
 *
 *   export const sell = onDrawer(commands.sell);
 */
export const onDrawer = (command) => async (store, input, ctx) => {
  const made = await command(store, input, ctx);
  const accounts = made.steps.filter((step) => step.op === 'create' && step.contentType === 'payment').map((step) => accountOf(step.data));
  const found = await Promise.all(made.steps.map(async ({ op, contentType, transition: name, id, data }) => {
    if (op === 'create') return DRAWER_MONEY.includes(contentType) ? data : {};
    if (name === 'Close') return { Shift: id };
    return name === 'Void' ? (await store.get(id))?.data ?? {} : {};
  }));
  // A sale that is made in this save cannot be changed by anyone else yet. Money given back belongs to the sale that was paid.
  const isNew = new Set(made.steps.filter((step) => step.op === 'create').map((step) => step.id));
  const paid = await Promise.all(found.map(async ({ RefundOf }) => (RefundOf ? (await store.get(RefundOf))?.data.Sale : null)));
  const books = made.steps.some(({ contentType }) => contentType === 'journal') ? [BOOKS] : [];
  const bills = [...books, ...found.flatMap(({ Booking, ToBill, Sale }) => [Booking, ToBill, Sale]), ...paid, ...accounts].filter((id) => !isNew.has(id));
  const steps = inTurn(ctx, { bills, shifts: found.map(({ Shift }) => Shift) }, made.steps);
  if (steps.length > STEP_LIMIT) fail(made.tooMany ?? 'This is too much for one step. Do it in smaller parts.');
  return { ...made, steps };
};
