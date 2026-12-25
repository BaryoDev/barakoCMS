// One payment of a customer, shared out over what they owe in every part of the business.
import { CommandError } from '../../../engine/errors.mjs';
import { dec } from '../../../shell/kit.mjs';
import { owedAccount, partsOf } from '../../shared/owed.mjs';
import { onDrawer } from '../../shared/turns.mjs';
import { typed } from './common.mjs';

export { accountStatement, owedAccount, owedAccounts, partsOf } from '../../shared/owed.mjs';

const ZERO = dec(0);
const STEP_LIMIT = 100;
const LAST_DAY = '9999-12-31';
const total = (rows, field) => rows.reduce((sum, row) => sum.add(dec(row[field] ?? 0)), ZERO);

/** How an amount is shared out, oldest first, over the chosen items: [{ item, amount }]. What is more than all of them stays in `over`. */
export function shareOut(items, amount) {
  let left = dec(amount);
  const shares = items.map((item) => {
    const part = left.min(item.owed);
    left = left.sub(part);
    return { item, amount: part };
  });
  return { shares, over: left };
}

/** The items a payment can go to. */
export const payable = (account) => account.items.filter((item) => item.owed.cmp(ZERO) > 0);

/** collectOwed({ customer, amount, method, tendered, reference, bank, chequeNumber, note, only: [item keys] }): one payment in one step, whatever parts it pays for. */
async function collectShares(store, { customer, only, tendered, ...payment }, ctx) {
  const refuse = (message, field) => { throw new CommandError(message, { field }); };
  const { account } = await owedAccount(store, { id: customer, date: LAST_DAY }, ctx);
  const items = account ? payable(account).filter((item) => !only || only.includes(item.key)) : [];
  if (items.length === 0) refuse('Nothing is owed on what you chose.', 'amount');
  const amount = typed(payment.amount);
  if (amount.cmp(ZERO) <= 0) refuse('The amount must be above zero.', 'amount');
  const { shares, over } = shareOut(items, amount);
  if (!over.isZero()) refuse(`Only ${total(items, 'owed').toFixed(2)} is owed on what you chose.`, 'amount');
  const { parts } = partsOf(store, ctx);
  const paid = shares.filter((share) => !share.amount.isZero());
  // The cash handed over goes with the last payment into the drawer, which then also gives the change.
  const last = paid.findLast(({ item }) => parts.find(({ part }) => part === item.part).drawer);
  const change = tendered ? typed(tendered).sub(amount) : ZERO;
  if (change.cmp(ZERO) < 0) refuse('This is less than the amount to pay.', 'tendered');
  const steps = [];
  for (const share of paid) {
    const source = parts.find(({ part }) => part === share.item.part);
    const given = tendered && share === last ? { tendered: share.amount.add(change).toFixed(2) } : {};
    const made = await source.collect(store, { ...payment, ...given, item: share.item, amount: share.amount.toFixed(2) }, ctx);
    steps.push(...made.steps);
  }
  if (steps.length > STEP_LIMIT) refuse('This pays too many things at once. Choose fewer of them.', 'amount');
  const left = dec(account.owed).sub(amount);
  return { steps, key: ctx.id(), result: { amount: amount.toNumber(), change: change.toNumber(), left: left.toNumber(), paid: paid.map(({ item }) => item.number) } };
}

export const collectOwed = onDrawer(collectShares);
