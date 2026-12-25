import { ZERO, amountFrom, command, create, dayFrom, dec, fail, flat, getOne, isBlank, nowText, numberFrom, peso, stored, today, transition } from './common.mjs';
import { CLOSED_SHIFT, stillIn } from '../../../engine/still-in.mjs';
import { note } from './approvals.mjs';
import { mayGive } from '../../shared/approval.mjs';
import { drawerFigures } from '../../shared/drawer.mjs';
import { isLateShift } from '../../shared/own-shift.mjs';
import { staffOf } from './rooms.mjs';

/** { '1000': 2, '0.25': 4 } comes to 2,001.00. */
export function countTotal(pieces, field) {
  return Object.entries(pieces ?? {}).reduce((total, [value, count]) => {
    const many = numberFrom(count, field, 'The number of pieces') ?? ZERO;
    if (many.cmp(0) < 0 || !many.eq(many.floor())) fail('Pieces are counted in whole numbers.', field);
    return total.add(numberFrom(value, field, 'The value of a piece').mul(many));
  }, ZERO);
}

const hasPieces = (pieces) => pieces && Object.values(pieces).some((n) => !isBlank(n));

/** The amount written, or the pieces added up. When both are given they must agree. */
function cashCounted(amount, pieces, field, name) {
  const written = amountFrom(amount, field, name);
  if (!hasPieces(pieces)) return written ?? fail(`${name}: write the amount or count the pieces.`, field);
  const total = countTotal(pieces, field);
  if (written && !written.eq(total)) fail(`${name} is written as ${written.toFixed(2)}, but the pieces come to ${total.toFixed(2)}.`, field);
  return total;
}

export const NOT_LINKED = 'Your sign-in is not linked to your name in the staff list, so you cannot open a shift yet. Ask the owner: Setup, Staff says how it is linked.';

export async function openShift(store, input, ctx) {
  const drawer = String(input.drawer ?? '').trim() || fail('Write which drawer this is.', 'drawer');
  const openingCash = cashCounted(input.openingCash, input.openingCount, 'openingCash', 'The opening cash');
  if (openingCash.cmp(0) < 0) fail('The opening cash cannot be below zero.', 'openingCash');
  const cashier = input.cashier ? await getOne(store, 'staff', input.cashier, 'Choose the cashier.', 'cashier') : await staffOf(store, ctx);
  const me = await staffOf(store, ctx);
  if (cashier && me && cashier.id !== me.id) fail(`A shift is opened by the person who works in it. Ask ${cashier.Name} to sign in.`, 'cashier');
  if (!cashier?.UserId) fail(NOT_LINKED, 'cashier');
  if (cashier.Inactive) fail(`${cashier.Name} is marked as having left in the staff list, so no shift is opened in that name. The owner can change that in Setup, Staff.`, 'cashier');
  const open = (await stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT })).map(flat);
  const same = open.find((shift) => shift.Drawer === drawer);
  if (same) fail(`Drawer ${drawer} already has an open shift, ${same.Number || 'number follows'}. Close it first.`, 'drawer');
  const businessDate = isBlank(input.businessDate) ? today(ctx) : dayFrom(input.businessDate, 'businessDate', 'business');
  // A shift for late entries of an earlier day stands beside the one of today. The night shift does not: it is closed first.
  const mine = open.filter((shift) => shift.Cashier === cashier.id);
  const own = mine.find((shift) => shift.BusinessDate === businessDate || (businessDate === today(ctx) && !isLateShift(shift)));
  if (own) fail(`You already have an open shift at drawer ${own.Drawer}, ${own.Number || 'number follows'}. Close it first.`, 'drawer');
  const id = ctx.id();
  const step = create('shift', id, {
    Key: id, Cashier: cashier.id, Drawer: drawer, BusinessDate: businessDate, OpenedAt: nowText(ctx), OpeningCash: stored(openingCash), OpeningCount: hasPieces(input.openingCount) ? input.openingCount : null,
  });
  return command(ctx, [step], { id, shift: id, businessDate, openingCash: stored(openingCash) });
}

/** Counted less expected by means, null for what was not counted. When more was given back than taken by card or cheque there is no slip to count: that is nought. */
export const differencesOf = (counted, expected) => Object.fromEntries(Object.entries(counted).map(([name, amount]) => {
  const due = dec(expected[name] ?? 0);
  return [name, isBlank(amount) ? null : stored(dec(amount).sub(name === 'cash' || due.cmp(0) > 0 ? due : ZERO))];
}));

const COUNTED = { cash: 'cash is', card: 'card slips are', cheque: 'cheques are', other: 'e-wallet and bank transfers are' };

/** What does not agree, in words: 'The cheques are short by PHP 100.00.' */
export const differencesInWords = (differences) => Object.entries(differences ?? {}).filter(([, amount]) => amount)
  .map(([name, amount]) => `The ${COUNTED[name]} ${amount < 0 ? 'short' : 'over'} by ${peso(Math.abs(amount))}.`).join(' ');

/** Counts the drawer. OverShort and the books are about cash only; card, cheque and other slips are compared one by one, and a difference needs a note too. */
export async function closeShift(store, input, ctx) {
  const shift = await getOne(store, 'shift', input.shift ?? ctx.shift, 'Choose the shift to close.', 'shift');
  if (shift.state !== 'Open') fail(`${shift.Number ? `Shift ${shift.Number}` : 'This shift, number follows,'} is already closed.`, 'shift');
  const me = await staffOf(store, ctx);
  if (me && me.id !== shift.Cashier && !mayGive(me)) fail('This is the shift of somebody else. Ask them to close it, or the owner or a supervisor.', 'shift');
  const { payments, capped: _, ...figures } = await drawerFigures(store, shift);
  const counted = { cash: cashCounted(input.counted?.cash, input.count, 'cash', 'The cash counted') };
  for (const name of ['card', 'cheque', 'other']) counted[name] = amountFrom(input.counted?.[name], name, 'The amount counted');
  if (counted.cash.cmp(0) < 0) fail('The cash counted cannot be below zero.', 'cash');

  const { expected } = figures;
  const overShort = stored(counted.cash.sub(expected.cash));
  const amounts = Object.fromEntries(Object.entries(counted).map(([name, amount]) => [name, amount ? stored(amount) : null]));
  const differences = differencesOf(amounts, expected);
  const words = differencesInWords(differences);
  if (words && isBlank(String(input.note ?? '').trim())) fail(`${words} Count again, or write a note.`, 'note');
  const report = { businessDate: shift.BusinessDate, drawer: shift.Drawer, payments: payments.length, ...figures, counted: amounts, differences, overShort };
  const step = transition(shift.id, 'Close', {
    Key: shift.id, ClosedAt: nowText(ctx), CountedCash: amounts.cash, CountedCard: amounts.card, CountedCheque: amounts.cheque, CountedOther: amounts.other,
    ClosingCount: hasPieces(input.count) ? input.count : null, ExpectedCash: expected.cash, ExpectedOther: stored(dec(expected.card).add(expected.cheque).add(expected.other)),
    OverShort: overShort, Report: report, CloseNote: input.note,
  });
  const steps = [step];
  if (words) {
    steps.push(note(ctx, { action: 'Shift closed over or short', subject: `Shift ${shift.Number ?? ''}`.trim(), id: shift.id, detail: words.slice(0, -1), reason: input.note }, { staff: me }));
  }
  return command(ctx, steps, { id: shift.id, shift: shift.id, businessDate: shift.BusinessDate, expected, counted: amounts, differences, overShort });
}
