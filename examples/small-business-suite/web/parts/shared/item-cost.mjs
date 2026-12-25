// What the cost of an item means, and the only way to put a cost next to a price or next to another cost.
//
// `Cost` on an item is what the business pays for one of its smallest unit: the amount on the supplier's paper, with the VAT in it when the supplier
// charges VAT. It is written that way everywhere: on the item, on an order, on a price that was set or suggested, and on a delivery that says so.
//
//   the business     the item              the supplier    VAT in the cost    what it really costs
//   registered       with VAT              charges VAT     yes                the cost without its VAT, which the business claims back
//   registered       with VAT              charges none    no                 the cost
//   registered       exempt or zero-rated  either          not taken out      the cost
//   not registered   either                either          not taken out      the cost, because that VAT is not claimed back
//
// VAT is claimed back with the paper of a delivery. So the value of delivered goods, their average cost and the cost of selling them have no VAT in
// them, and what has no delivery keeps its cost whole: goods that a count or a correction brings in where there is no average yet, and an item without
// stock.
// What an item earns is its price without VAT less what it really costs.
// The mark-up is the price over the cost, both as they are written. The server works it out and keeps it, so it is never worked out another way.
import { dec } from '../../engine/decimal.mjs';

const isTaxed = (tax, vat) => Boolean(tax?.VatRegistered) && (vat ?? 'Vatable') === 'Vatable';

/** The rate of the VAT inside a cost, 0 when there is none to take out. `vat` is that of the item. Nobody told means that the supplier charges VAT. */
export const vatInCost = (tax, vat, { chargesVat = true } = {}) => (isTaxed(tax, vat) && chargesVat ? tax.VatRate : 0);

/** The rate of the VAT inside a price, 0 when there is none. */
export const vatInPrice = (tax, vat) => (isTaxed(tax, vat) && tax.PricesIncludeVat ? tax.VatRate : 0);

export const withoutVat = (amount, rate) => dec(amount).div(dec(1).add(rate));

/** A cost with VAT of one rate in it, as a supplier with the other rate would write it, so that two costs can be compared. */
export const costAtRate = (cost, rate, wanted) => (dec(rate).eq(wanted) ? dec(cost) : withoutVat(cost, rate).mul(dec(1).add(wanted)));

/** What was paid for one of the smallest unit on a line of a delivery, the way it is written on the item. */
export const paidForOne = (line) => dec(line.LineTotal).div(dec(line.Qty).mul(line.Factor));

/** What one earns: the price without its VAT, and that less the cost without its VAT. */
export function earnings({ cost, price, vat, chargesVat }, tax) {
  const net = withoutVat(price, vatInPrice(tax, vat));
  return { net, amount: net.sub(withoutVat(cost, vatInCost(tax, vat, { chargesVat }))) };
}
