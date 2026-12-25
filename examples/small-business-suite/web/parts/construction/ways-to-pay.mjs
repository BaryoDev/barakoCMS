// How a client pays or is paid back: what the business listed under Ways to pay, or the plain kinds while that list is empty.
const KINDS = { Cash: 'Cash', Cheque: 'Cheque', BankTransfer: 'Bank transfer', EWallet: 'E-wallet', Card: 'Card' };
const plain = Object.entries(KINDS).map(([kind, name]) => ({ id: kind, name, kind, needsReference: false }));

/** Each { id, name, kind, needsReference }. What is not money that moves now, such as charging to an account, is left out. */
export async function waysToPay(store) {
  if (!store.can('read', 'payMethod')) return plain;
  const listed = (await store.list('payMethod')).filter(({ data }) => !data.Inactive && KINDS[data.Kind]).sort((a, b) => (a.data.Sort ?? 99) - (b.data.Sort ?? 99));
  return listed.length === 0 ? plain : listed.map(({ id, data }) => ({ id, name: data.Name, kind: data.Kind, needsReference: Boolean(data.NeedsReference) }));
}

/** The way that was chosen by its id. A page of an earlier edition sends a kind only, which is still taken. */
export const wayOf = (ways, wanted) => ways.find(({ id }) => id === wanted) ?? plain.find(({ kind }) => kind === wanted) ?? null;

/** What the entry keeps of it. */
export const paidBy = ({ id, kind }) => ({ MethodKind: kind, Method: id === kind ? undefined : id });
