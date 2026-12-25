// What a customer still owes the whole business after paying at the till, in words. The till knows only its own sales.
import { dec, money } from '../../../shell/kit.mjs';
import { owedAccount } from '../../shared/owed.mjs';

const LAST_DAY = '9999-12-31';
const MOST_NAMED = 3;
const php = (amount) => money(amount, { currency: true });
const sumOf = (items) => items.reduce((total, { owed }) => total.add(owed), dec(0));

/** Everything this customer owes now, over all parts: { items, hidden }, or null when it is not known. */
export async function standingOf(store, customer, ctx) {
  let entry = customer ? await store.get(customer) : null;
  for (let hops = 0; entry?.state === 'Merged' && hops < 20; hops++) entry = await store.get(entry.data.MergedInto);
  const { account, hidden } = entry ? await owedAccount(store, { id: entry.id, date: LAST_DAY }, ctx) : {};
  return account ? { items: account.items, hidden } : null;
}

const whatFor = ({ part, what, number }) => `${part === 'hotel' ? `${what[0].toLowerCase()}${what.slice(1)}` : what}${number ? `, ${number}` : ''}`;

/** `standing` is from before the payment, and `left` is what the till says is left: on the sale when `onSale`, or else on all sales of the customer. */
export function stillOwed({ standing, amount, left, onSale }) {
  if (!standing) {
    const where = onSale ? 'on this sale' : 'at the till';
    return dec(left).cmp(0) > 0 ? `${php(left)} is still owed ${where}.` : `Nothing more is owed ${where}.`;
  }
  const { items, hidden } = standing;
  const atTill = sumOf(items.filter(({ part }) => part === 'pos')).sub(dec(amount));
  const total = sumOf(items).sub(dec(amount));
  const unseen = hidden.length > 0 && `You may not see what is owed to: ${hidden.join(', ')}.`;
  if (total.cmp(0) <= 0) return unseen ? `Nothing more is owed at the till. ${unseen}` : 'Nothing is owed any more.';
  const others = items.filter(({ part, owed }) => part !== 'pos' && owed.cmp(0) > 0);
  const open = [atTill.cmp(0) > 0 && [atTill, 'goods from the till'], ...others.map((item) => [item.owed, whatFor(item)])].filter(Boolean);
  const named = open.length === 1 ? ` for ${open[0][1]}` : `: ${open.slice(0, MOST_NAMED).map(([owed, what]) => `${money(owed)} for ${what}`).join('; ')}${open.length > MOST_NAMED ? `; and ${open.length - MOST_NAMED} more` : ''}`;
  return [`${php(total)} is still owed${named}.`, unseen].filter(Boolean).join(' ');
}
