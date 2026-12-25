// Closing the drawer at the till. Opening it is the same as at the front desk.
import { amountFrom, command, dec, fail, getOne, isBlank, nowText, stored, transition } from '../../inventory/commands/common.mjs';
import { countTotal } from '../../hotel/commands/shifts.mjs';
import { drawerFigures } from '../reports/shift.mjs';

export { openShift } from '../../hotel/commands/shifts.mjs';

function cashCounted(input) {
  const written = amountFrom(input.counted?.cash, 'cash', 'The cash counted');
  const pieces = Object.entries(input.count ?? {}).filter(([, many]) => !isBlank(many));
  if (pieces.length === 0) return written ?? fail('Count the cash: write the amount, or count the pieces.', 'cash');
  const total = countTotal(Object.fromEntries(pieces), 'cash');
  if (written && !written.eq(total)) fail(`The cash is written as ${written.toFixed(2)}, but the pieces come to ${total.toFixed(2)}.`, 'cash');
  return total;
}

/** { shift, counted: { cash, card, cheque, other }, count: { '1000': 2 }, note }. */
export async function closeShift(store, input, ctx) {
  const shift = await getOne(store, 'shift', input.shift ?? ctx.shift, 'Choose the shift to close.', 'shift');
  if (shift.state !== 'Open') fail(`${shift.Number ? `Shift ${shift.Number}` : 'This shift, number follows,'} is already closed.`, 'shift');
  const { payments, capped, ...figures } = await drawerFigures(store, shift);
  if (capped) fail('This shift has too many payments to add up here. Ask the owner for help.', 'shift');
  const cash = cashCounted(input);
  if (cash.cmp(0) < 0) fail('The cash counted cannot be below zero.', 'cash');
  const others = ['card', 'cheque', 'other'].map((means) => [means, amountFrom(input.counted?.[means], means, 'The amount counted')?.toNumber() ?? null]);
  const counted = { cash: stored(cash), ...Object.fromEntries(others) };
  const { expected } = figures;
  const differences = Object.fromEntries(Object.entries(counted).map(([means, amount]) => [means, isBlank(amount) ? null : stored(dec(amount).sub(expected[means]))]));
  const Report = { businessDate: shift.BusinessDate, drawer: shift.Drawer, payments: payments.length, ...figures, counted, differences, overShort: differences.cash };
  const step = transition(shift.id, 'Close', {
    Key: shift.id, ClosedAt: nowText(ctx), CountedCash: counted.cash, CountedCard: counted.card, CountedCheque: counted.cheque, CountedOther: counted.other,
    ClosingCount: Object.keys(input.count ?? {}).length > 0 ? input.count : undefined, ExpectedCash: expected.cash,
    ExpectedOther: stored(dec(expected.card).add(expected.cheque).add(expected.other)), OverShort: differences.cash, Report, CloseNote: input.note,
  });
  return command(ctx, [step], { id: shift.id, shift: shift.id, businessDate: shift.BusinessDate, expected, counted, differences, overShort: differences.cash });
}
