// What customers owe on account for their stays: put there by a payment on credit, taken off by money received later.
import { addDays, cmp, flat, isBlank, listAll, listSome } from './common.mjs';
import { openBills } from './bill-sums.mjs';
import { customerIds } from './customers.mjs';
import { creditLeft } from './money.mjs';

const ofStay = (payment) => payment.Booking && (payment.MethodKind === 'OnCredit' || payment.Kind === 'OnAccount');
const USUAL_DAYS = 30;

/** One row for each stay with anything on account, oldest first: { booking, date, due, payments, owed }. Without a customer, only the stays that are still owed. */
export async function stayAccounts(store, { customer, date = '9999-12-31' } = {}) {
  const wanted = customer ? (await customerIds(store, customer)).map((Customer) => ({ Customer }))
    : [...await openBills(store, date)].filter(([, { account }]) => !account.isZero()).map(([Booking]) => ({ Booking }));
  const [settings, ...found] = await Promise.all([
    store.definition('shopSetting') ? listSome(store, 'shopSetting', { limit: 1 }) : [], ...wanted.map((where) => listAll(store, 'payment', { where, state: 'Posted' })),
  ]);
  const days = Number(settings[0]?.CreditDays ?? USUAL_DAYS);
  const stays = new Map();
  for (const payment of found.flat()) {
    if (!ofStay(payment) || payment.BusinessDate > date) continue;
    stays.set(payment.Booking, [...(stays.get(payment.Booking) ?? []), payment]);
  }
  const rows = await Promise.all([...stays].map(async ([id, payments]) => {
    const first = payments.filter((p) => p.Kind === 'Payment').map((p) => p.BusinessDate).sort()[0] ?? payments[0].BusinessDate;
    const booking = flat(await store.get(id));
    const agreed = (await store.get(booking.Customer))?.data.DaysToPay;
    return { booking, payments, date: first, due: addDays(first, Number(agreed ?? days)), owed: creditLeft(payments) };
  }));
  return rows.sort((a, b) => cmp(a.date, b.date) || cmp(a.booking.Number, b.booking.Number));
}

/** What somebody has to agree to: how far this goes over the customer's limit, or all of it when no limit is written down. */
export const overLimit = (customer, owed, more) => (isBlank(customer.CreditLimit) ? more : owed.add(more).sub(customer.CreditLimit));
