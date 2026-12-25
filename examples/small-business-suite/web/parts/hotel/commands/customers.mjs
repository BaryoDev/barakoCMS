// One person can be on the list twice. Merging keeps both entries: the one given up points to the one that stays.
import { command, fail, getOne, isBlank, listAll, transition } from './common.mjs';
import { approval, note } from './approvals.mjs';

export const CUSTOMER_FIELDS = ['LastName', 'FirstName', 'Company', 'Phone', 'Email', 'Address', 'Nationality', 'BirthDate', 'IdKind', 'IdNumber', 'CreditLimit', 'Notes'];
const KEPT_FIELDS = [...CUSTOMER_FIELDS, 'DaysToPay'];
export const nameOf = (customer) => [customer.FirstName, customer.LastName].filter(Boolean).join(' ');

/** The entry that stands for this customer now, however many times it was merged. */
export async function currentCustomer(store, id, field = 'customer') {
  let found = await getOne(store, 'customer', id, 'Choose the guest again.', field);
  for (let hops = 0; found.state === 'Merged' && hops < 20; hops++) found = await getOne(store, 'customer', found.MergedInto, 'Choose the guest again.', field);
  return found;
}

/** The customer to show for a booking: the entry that stands for them now, or nothing. */
export const customerNow = async (store, id) => (isBlank(id) || !await store.get(id) ? null : currentCustomer(store, id));

/** This customer and everyone merged into them, so that nothing booked under an old entry is lost. */
export async function customerIds(store, id) {
  const ids = new Set([id]);
  for (const one of ids) for (const old of await listAll(store, 'customer', { where: { MergedInto: one } })) ids.add(old.id);
  return [...ids];
}

/**
 * { keep, merge, take: ['Phone', ...], reason, approvedBy }. The fields in `take` come from the one given up, and so does every field that is
 * empty on the one kept. A batch cannot edit an entry, so result.update is what to save on the kept customer afterwards:
 * store.update(update.id, update.data).
 */
export async function mergeCustomers(store, input, ctx) {
  const [keep, gone] = await Promise.all([getOne(store, 'customer', input.keep, 'Choose who stays on the list.', 'keep'), getOne(store, 'customer', input.merge, 'Choose who is the same person.', 'merge')]);
  if (keep.id === gone.id) fail('Choose two different customers.', 'merge');
  for (const [customer, field] of [[keep, 'keep'], [gone, 'merge']]) if (customer.state === 'Merged') fail(`${nameOf(customer)} was already merged into someone else.`, field);
  if (!store.can('transition', 'customer', 'Merge')) fail('Only the owner or a supervisor can merge customers. Ask one of them to sign in.', 'merge');
  const who = await approval(store, input, ctx, 'Merging two customers');
  const take = new Set(input.take ?? []);
  const data = Object.fromEntries(KEPT_FIELDS.map((name) => [name, (take.has(name) || isBlank(keep[name])) && !isBlank(gone[name]) ? gone[name] : keep[name]]).filter(([, value]) => !isBlank(value)));
  const isChanged = KEPT_FIELDS.some((name) => (data[name] ?? null) !== (keep[name] ?? null));
  const steps = [
    transition(gone.id, 'Merge', { MergedInto: keep.id }),
    note(ctx, { action: 'Customers merged', subject: `Customer ${nameOf(keep)}`, id: keep.id, detail: `${nameOf(gone)}${gone.Phone ? `, ${gone.Phone}` : ''} is now ${nameOf(keep)}`, reason: input.reason }, who),
  ];
  return command(ctx, steps, { id: keep.id, customer: keep.id, merged: gone.id, update: isChanged ? { id: keep.id, data } : null });
}
