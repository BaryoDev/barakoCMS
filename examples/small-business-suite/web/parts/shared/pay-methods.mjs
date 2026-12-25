import { CLOSED_SHIFT, stillIn } from '../../engine/still-in.mjs';

/** A way to pay by its id, its name or its kind. The id may be one that is not in use any more, because an old payment keeps it. By name or kind, one in use comes first. */
export function findMethod(methods, wanted) {
  const byUse = [...methods].sort((a, b) => Boolean(a.Inactive) - Boolean(b.Inactive));
  return methods.find((m) => m.id === wanted) ?? byUse.find((m) => m.Name === wanted) ?? byUse.find((m) => m.Kind === wanted);
}

/** Why a way to pay cannot be switched off now, or change to another kind, or null. `after` is the entry as it would be, `others` are the rest of the list. */
export async function mustStay(store, { before, after, others }) {
  if (after.Kind === before.Kind && !after.Inactive) return null;
  if (before.Kind === 'Cash' && !before.Inactive && !others.some((m) => m.Kind === 'Cash' && !m.Inactive)) return 'This is the only way to pay in cash. Add another one first.';
  if (before.Kind === 'FromDeposit') return 'This one has to stay. A bill is paid with it out of a deposit.';
  if (before.Inactive) return null;
  for (const shift of await stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT })) {
    const used = await Promise.all(['payment', 'supplierPayment'].filter((type) => store.definition(type)).map((type) => store.list(type, { where: { Shift: shift.id, Method: before.id } })));
    if (used.flat().length > 0) return `${before.Name} was used in ${shift.data.Number ?? 'a shift'}, which is still open. Close that shift first, so that its money is counted.`;
  }
  return null;
}
