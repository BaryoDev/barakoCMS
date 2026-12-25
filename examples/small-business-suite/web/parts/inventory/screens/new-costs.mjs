// Goods that came at another cost than the one on the item. A price never changes by itself, so somebody has to be told.
import { isBlank, orZero } from '../commands/common.mjs';
import { costAtRate, paidForOne, vatInCost } from '../../shared/item-cost.mjs';
import { markupFrom, sameMarkup } from '../../hotel/screens/item-price.mjs';
import { lineOfCost } from '../item-costs.mjs';

/**
 * One row for each item of a delivery that really cost another amount than the one on the item. Only the last delivery of an item says what it costs
 * now. `tax` is the setting of the day, `vatOf` gives the VAT class of an item, `linesOf` its delivery lines with the newest first, and `free` holds
 * the suppliers that charge no VAT. When one of the two costs has VAT in it and the other has none, the mark-ups and the price are worked out as if
 * the new one were written like the old one, and the row says so in `isMixed`. A cost of an item that was never bought before is taken as one like this.
 */
export function newCosts(receipt, { tax, vatOf, linesOf, free }) {
  if (receipt.isReturn) return [];
  const rateFrom = (item, supplier) => vatInCost(tax, vatOf(item), { chargesVat: !free.has(supplier) });
  const isLast = (line) => linesOf(line.Item).find((other) => !other.ReturnOf)?.Receipt === receipt.id;
  const rows = receipt.lines.filter((line) => line.item && isLast(line) && !isBlank(line.item.Cost) && orZero(line.item.Price).cmp(0) > 0).map((line) => {
    const { item } = line;
    const cost = paidForOne(line).round(2);
    if (cost.eq(item.Cost)) return null;
    const before = lineOfCost(item.Cost, linesOf(line.Item).filter((other) => other.Receipt !== receipt.id)) ?? line;
    const [rate, rateBefore] = [rateFrom(line.Item, line.Supplier), rateFrom(line.Item, before.Supplier)];
    const [compared, was, price] = [costAtRate(cost, rate, rateBefore).round(2).toString(), String(item.Cost), String(item.Price)];
    return {
      id: line.id, item, name: item.Name, costBefore: item.Cost, cost: cost.toNumber(), isMixed: rate !== rateBefore, price: item.Price, markup: markupFrom(compared, price), markupBefore: markupFrom(was, price),
      otherPrice: sameMarkup({ agreedCost: was, cost: compared, price })?.price ?? null,
    };
  });
  return rows.filter((row, i) => row && row.otherPrice !== null && rows.findIndex((other) => other?.item.id === row.item.id) === i);
}
