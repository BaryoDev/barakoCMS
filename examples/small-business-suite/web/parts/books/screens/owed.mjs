// One payment of a customer, shared out over what they owe in every part of the business.
import { CommandError } from '../../../engine/errors.mjs';
import { dec } from '../../../shell/kit.mjs';
import { owedAccount, partsOf } from '../../shared/owed.mjs';
import { STEP_LIMIT } from '../../hotel/commands/common.mjs';
import { TURN_STEPS, onDrawer } from '../../shared/turns.mjs';
import { typed } from './common.mjs';

export { accountStatement, owedAccount, owedAccounts, partsOf } from '../../shared/owed.mjs';

const ZERO = dec(0);
const LAST_DAY = '9999-12-31';
const TOO_MANY = 'This pays too many things at once. Choose fewer of them.';
/** So many payments fit in one save at the most: each takes a turn beside itself. */
const MOST = Math.floor(STEP_LIMIT / (TURN_STEPS + 1));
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

/** Items one after another that their part takes the money for in one go, so that it reads them together. */
function inGroups(shares, parts) {
  const groups = [];
  for (const share of shares) {
    const source = parts.find(({ part }) => part === share.item.part);
    const last = groups.at(-1);
    if (source.together && last?.source === source && last.shares[0].item.customer === share.item.customer) last.shares.push(share);
    else groups.push({ source, shares: [share] });
  }
  return groups;
}

/** The items a payment can go to. */
export const payable = (account) => account.items.filter((item) => item.owed.cmp(ZERO) > 0);

/**
 * collectOwed({ customer, amount, method, tendered, reference, bank, chequeNumber, note, only: [item keys] }): one payment in one step, whatever parts it pays
 * for. With inParts it takes as much as one step holds. `rest` is then what is still to be taken, with next: { only } for the step after it (see in-parts.mjs).
 */
async function collectShares(store, { customer, only, tendered, inParts, ...payment }, ctx) {
  const refuse = (message, field) => { throw new CommandError(message, { field }); };
  const { account } = await owedAccount(store, { id: customer, date: LAST_DAY }, ctx);
  const items = account ? payable(account).filter((item) => !only || only.includes(item.key)) : [];
  if (items.length === 0) refuse('Nothing is owed on what you chose.', 'amount');
  const amount = typed(payment.amount);
  if (amount.cmp(ZERO) <= 0) refuse('The amount must be above zero.', 'amount');
  const { shares, over } = shareOut(items, amount);
  if (!over.isZero()) refuse(`Only ${total(items, 'owed').toFixed(2)} is owed on what you chose.`, 'amount');
  const { parts } = partsOf(store, ctx);
  const wanted = shares.filter((share) => !share.amount.isZero());
  if (wanted.length > MOST && !inParts) refuse(TOO_MANY, 'amount');
  // The cash handed over goes with the last payment into the drawer, which then also gives the change.
  const last = wanted.findLast(({ item }) => parts.find(({ part }) => part === item.part).drawer);
  const change = tendered ? typed(tendered).sub(amount) : ZERO;
  if (change.cmp(ZERO) < 0) refuse('This is less than the amount to pay.', 'tendered');
  const steps = [];
  const paid = [];
  for (const { source, shares: some } of inGroups(wanted.slice(0, MOST), parts)) {
    const sum = total(some, 'amount');
    const given = tendered && some.includes(last) ? { tendered: sum.add(change).toFixed(2) } : {};
    const made = await source.collect(store, { ...payment, ...given, items: some.map(({ item }) => item), amount: sum.toFixed(2) }, ctx);
    if (inParts && steps.length + made.steps.length + TURN_STEPS * (paid.length + some.length) > STEP_LIMIT) break;
    steps.push(...made.steps);
    paid.push(...some);
  }
  if (steps.length > STEP_LIMIT) refuse(TOO_MANY, 'amount');
  const taken = total(paid, 'amount');
  return {
    steps, key: ctx.id(),
    result: {
      amount: taken.toNumber(), change: paid.length === wanted.length ? change.toNumber() : 0, left: dec(account.owed).sub(taken).toNumber(), paid: paid.map(({ item }) => item.number),
      rest: amount.sub(taken).toNumber(), next: { only: items.slice(paid.length).map(({ key }) => key) },
    },
  };
}

export const collectOwed = onDrawer(collectShares);
