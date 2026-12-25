// Money that came in on an account. The till writes it as a payment of the sale, so it is known only by its place: a sale keeps with how many payments it
// was finished, and what came after those was received on account.

/** The first payment of a sale is never a later one, so most sales are not read. */
const mayBeLater = (payment) => Boolean(payment.Sale) && payment.Kind === 'Payment' && payment.Seq > 1;
export const isCollectedOn = (sale) => (payment) => mayBeLater(payment) && typeof sale?.Tenders === 'number' && payment.Seq > sale.Tenders;

/** The same payments, those of a till sale that came in later with `isCollected` and the number of their sale. */
export async function markCollected(store, payments) {
  if (!store.definition('sale') || !store.can('read', 'sale')) return payments;
  const wanted = [...new Set(payments.filter(mayBeLater).map((p) => p.Sale))];
  const sales = new Map((await Promise.all(wanted.map((id) => store.get(id)))).filter(Boolean).map(({ id, data }) => [id, data]));
  return payments.map((p) => (isCollectedOn(sales.get(p.Sale))(p) ? { ...p, isCollected: true, saleNumber: sales.get(p.Sale).Number ?? '' } : p));
}

/** The hotel writes money received on account with its own kind. The till uses that kind for the charge, which is no money. */
export const isReceivedOnAccount = (p) => p.MethodKind !== 'OnCredit' && (p.Kind === 'OnAccount' || p.isCollected === true);
