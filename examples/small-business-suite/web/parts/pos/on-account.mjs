// Which sales on account may still be owed. A busy shop sells on account many times a day for years, and nearly all of it is paid. So the money put on
// account and the money that pays it off are added up by sale, from the balances kept nearest to the day, and only the sales with something left are opened.
import { ZERO, dec, has } from '../inventory/commands/common.mjs';
import { countOf, whole } from '../../engine/whole.mjs';
import { ONCE, fromNearest, keepSum, mayKeep } from '../shared/kept.mjs';

const KEPT = 'tillAccounts';
const CHARGED = { MethodKind: 'OnCredit' };
const SETTLED = { Settles: 'Account' };
const VOIDED = { VoidReason: { ne: '' } };

const countsUntil = (store) => async (until) => {
  const count = (where) => countOf(store, 'payment', { ...where, BusinessDate: { lte: until } });
  const [charged, settled, chargedVoid, settledVoid] = await Promise.all([count(CHARGED), count(SETTLED), count({ ...CHARGED, ...VOIDED }), count({ ...SETTLED, ...VOIDED })]);
  return { charged, settled, chargedVoid, settledVoid };
};

/** Adds up by sale what was put on account less goods taken off it and money received for it, of the payments that fit. */
async function addUp(store, where, left, { sign = 1, most } = {}) {
  const [charged, settled] = await Promise.all([CHARGED, SETTLED].map((kind) => whole(store, 'payment', { where: { ...where, ...kind }, state: 'Posted' }, { most })));
  const add = ({ data }, amount) => { if (data.Sale) left.set(data.Sale, (left.get(data.Sale) ?? ZERO).add(amount.mul(sign))); };
  for (const entry of charged) add(entry, entry.data.Kind === 'Refund' ? dec(entry.data.Amount).neg() : dec(entry.data.Amount));
  for (const entry of settled) add(entry, dec(entry.data.Amount).neg());
  return left;
}

const isOpen = ([, amount]) => !amount.isZero();

/**
 * The ids of the sales that may have something owed at the end of `date`, of one customer or of all. Money of an earlier edition does not say that it paid
 * an account, so a sale may be among them that is paid: the sale itself, with all its payments, decides.
 */
export async function salesMaybeOwed(store, { customer, date = '9999-12-31' } = {}) {
  if (customer) return [...await addUp(store, { Customer: customer, ...(date < '9999' && { BusinessDate: { lte: date } }) }, new Map())].filter(isOpen).map(([id]) => id);
  return [...await leftAt(store, date)].filter(isOpen).map(([id]) => id);
}

const leftAt = (store, date, { most, ...options } = {}) => fromNearest(store, KEPT, date, countsUntil(store), async (kept) => {
  const left = new Map((kept?.rows ?? []).map((row) => [row.Sale, dec(row.Left)]));
  if (kept?.until === date) return left;
  const isLater = kept && kept.until > date;
  const [older, newer] = isLater ? [date, kept.until] : [kept?.until, date];
  return addUp(store, { BusinessDate: { ...(older && { gt: older }), lte: newer } }, left, { sign: isLater ? -1 : 1, most });
}, options);

/** Keeps what was left on each sale at the end of a day, unless that is done. True when it was kept now. */
export async function keepTillAccounts(store, ctx, until) {
  if (!mayKeep(store) || !has(store, 'sale') || !store.can('read', 'payment')) return false;
  const read = async () => [...await leftAt(store, until, { most: ONCE, before: true })].filter(isOpen).map(([Sale, amount]) => ({ Sale, Left: amount.toNumber() }));
  return keepSum(store, ctx, { of: KEPT, until, countsNow: countsUntil(store), read });
}
