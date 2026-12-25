// Goods that came at another cost than the one on the item. A price never changes by itself, so somebody has to be told.
import { dec, isBlank, orZero } from '../commands/common.mjs';
import { markupFrom, sameMarkup } from '../../hotel/screens/item-price.mjs';

/** The cost of one of the smallest unit, the way it is written on the item. */
const costOfOne = (line) => dec(line.UnitCost).mul(line.Qty).sub(orZero(line.AmountOff)).div(dec(line.Qty).mul(line.Factor)).round(2);

/** One row for each item of a delivery whose cost is not the one on the item. Only the last delivery of an item says what it costs now. `receipts` has the newest first. */
export function newCosts(receipt, receipts) {
  if (receipt.isReturn) return [];
  const isLast = (line) => receipts.find((row) => !row.isReturn && row.lines.some((other) => other.Item === line.Item))?.id === receipt.id;
  const rows = receipt.lines.filter((line) => line.item && isLast(line) && !isBlank(line.item.Cost) && orZero(line.item.Price).cmp(0) > 0).map((line) => {
    const [cost, item] = [costOfOne(line), line.item];
    const keeps = sameMarkup({ agreedCost: String(item.Cost), cost: cost.toString(), price: String(item.Price) });
    return { id: line.id, item, name: item.Name, costBefore: item.Cost, cost: cost.toNumber(), price: item.Price, markup: markupFrom(cost.toString(), String(item.Price)), markupBefore: markupFrom(String(item.Cost), String(item.Price)), otherPrice: keeps?.price ?? null };
  });
  return rows.filter((row, i) => row.otherPrice !== null && rows.findIndex((other) => other.item.id === row.item.id) === i);
}
