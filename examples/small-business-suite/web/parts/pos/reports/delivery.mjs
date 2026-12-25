// What the sales order and the delivery slip of one sale show.
import { byId } from '../../inventory/commands/common.mjs';
import { loadSale } from '../commands/money.mjs';
import { ticket } from './day.mjs';

const termsOf = (all) => {
  const payments = all.filter((p) => !p.isLater);
  const onCredit = payments.filter((p) => p.kind === 'OnAccount').length;
  if (onCredit === 0) return 'Cash';
  return onCredit === payments.length ? 'On credit' : 'Part cash, part on credit';
};

export async function deliveryPapers(store, { sale: id }) {
  const [paper, { sale, lines }] = await Promise.all([ticket(store, { sale: id }), loadSale(store, id)]);
  const items = byId((await Promise.all([...new Set(lines.map((line) => line.Item))].map((item) => store.get(item)))).map((entry) => ({ ...entry.data, id: entry.id })));
  const agreed = await Promise.all([...new Set([sale.ApprovedBy, ...lines.map((line) => line.ApprovedBy)].filter(Boolean))].map((id) => store.get(id)));
  return {
    ...paper, approvedBy: agreed.map((entry) => entry?.data.Name).filter(Boolean).join(', '), lines: paper.lines.map((line, index) => ({ ...line, code: items.get(lines[index].Item)?.Code ?? '' })),
    address: sale.DeliverTo ?? '', deliverOn: sale.DeliverOn ?? null, note: sale.DeliveryNote ?? '', terms: termsOf(paper.payments),
  };
}
