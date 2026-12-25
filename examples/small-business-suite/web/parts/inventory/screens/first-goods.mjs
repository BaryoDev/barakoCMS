import { html, Notice, useLoad } from '../../../shell/kit.mjs';
import { rateOf } from '../../shared/tax-rates.mjs';
import { vatInCost } from '../../shared/item-cost.mjs';
import { listAll } from '../commands/common.mjs';
import { readHere } from './data.mjs';

const NAMED = 3;
const namesOf = (rows) => [...rows.slice(0, NAMED).map((row) => row.name), rows.length > NAMED && `${rows.length - NAMED} more`].filter(Boolean).join(', ');

/** What tells whether goods that come in without a delivery are worth the cost on their item: `here` is the stock of the place. */
export async function readFirstGoods(store, place, day) {
  const [here, settings, terms] = await Promise.all([readHere(store, place), listAll(store, 'taxSetting'), store.definition('itemTerms') ? listAll(store, 'itemTerms') : []]);
  return { here, tax: rateOf(settings, day), vat: new Map(terms.map((row) => [row.Item, row.Vat])) };
}

/** The goods without an average cost in the place, `rows` as { item, name } that come in, and those of them whose cost has VAT in it. */
export function firstGoods(rows, { here, tax, vat }) {
  const first = rows.filter((row) => !(here.get(row.item)?.average > 0));
  return { first, taxed: first.filter((row) => vatInCost(tax, vat.get(row.item)) > 0) };
}

/** Says at what cost the first goods of a place are taken in. No form has a box for it, so it also says what to do instead. */
export function FirstGoods({ store, ctx, place, rows, then }) {
  const { value } = useLoad(() => readFirstGoods(store, place, ctx.businessDate), [store, place, ctx.businessDate]);
  if (!value) return null;
  const { first, taxed } = firstGoods(rows, value);
  if (first.length === 0) return null;
  return html`<${Notice} tone="info" title="These are taken in at the cost on the item">${namesOf(first)}: there is no average cost in this place yet.
    ${taxed.length > 0 && html` That cost has the VAT in it when the supplier charges VAT, and the VAT then stays in the value of the stock. There is no box for a cost here. To take them in without VAT, first write the cost without VAT on the item, then ${then}, and then write the old cost back.`}<//>`;
}
