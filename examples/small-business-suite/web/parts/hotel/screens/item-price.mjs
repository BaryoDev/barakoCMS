import { dec } from '../../../shell/kit.mjs';
import { earnings } from '../../shared/item-cost.mjs';

const blank = (x) => x === undefined || x === null || x === '';
export const number = (text) => { try { return blank(text) ? null : dec(String(text).replaceAll(',', '')); } catch { return null; } };

/** The tax row in force on the day, for telling the VAT inside a price. */
export const taxNow = (rows, day) => (rows ?? []).filter((t) => t.EffectiveFrom <= (day ?? '9999')).sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1))[0];

export const priceFrom = (cost, markup) => {
  const [c, m] = [number(cost), number(markup)];
  return c && m ? c.mul(dec(100).add(m)).div(100).toFixed(2) : null;
};
export const markupFrom = (cost, price) => {
  const [c, p] = [number(cost), number(price)];
  return c && p && !c.isZero() ? p.sub(c).div(c).mul(100).round(2).toString() : null;
};

const isPriced = (price) => { const p = number(price); return Boolean(p) && !p.isZero(); };

/**
 * What typing a cost, a mark-up or a price changes on the item form. A price that is there never follows the cost by itself: `agreedCost` is the cost it
 * was set for, so that the form can offer the price with the same mark-up. Only a new item whose mark-up was typed and not its price (`byMarkup`) has its price worked out as the cost is typed.
 */
export const typedPrice = (v, Price) => ({ Price, markup: markupFrom(v.Cost, Price) ?? '', agreedCost: v.Cost, byMarkup: false });
export const typedMarkup = (v, markup) => (priceFrom(v.Cost, markup) ? { markup, Price: priceFrom(v.Cost, markup), agreedCost: v.Cost, byMarkup: v.byMarkup || (v.isNew && !isPriced(v.Price)) } : { markup, byMarkup: v.byMarkup || (v.isNew && !isPriced(v.Price)) });
export function typedCost(v, Cost) {
  if (v.byMarkup || !isPriced(v.Price)) return priceFrom(Cost, v.markup) ? { Cost, Price: priceFrom(Cost, v.markup), agreedCost: Cost } : { Cost };
  return { Cost, markup: markupFrom(Cost, v.Price) ?? '' };
}

/** The price that keeps the mark-up a price had before its cost changed: { markup, price }, or nothing when there is nothing to choose. */
export function sameMarkup({ agreedCost, cost, price }) {
  const [before, now] = [number(agreedCost), number(cost)];
  const markup = markupFrom(agreedCost, price);
  if (!isPriced(price) || markup === null || !now || now.isZero() || before.eq(now)) return null;
  const other = priceFrom(cost, markup);
  return other === null || dec(other).eq(number(price)) ? null : { markup, price: other };
}

/** What one unit earns, without the VAT in the price and in the cost: { markup, amount, percent }. Nothing is said while the cost or the price is not set. */
export function earned({ cost, price, vat, chargesVat }, tax) {
  const [c, p] = [number(cost), number(price)];
  if (!c || !p || c.isZero() || p.isZero()) return { markup: null, amount: null, percent: null };
  const { net, amount } = earnings({ cost: c, price: p, vat, chargesVat }, tax);
  return { markup: markupFrom(cost, price), amount: amount.round(2).toFixed(2), percent: amount.div(net).mul(100).round(1).toString() };
}

/** `noVat` holds the items whose cost has no VAT in it, because their supplier charges none. */
export const profitOf = (item, lists, noVat) => earned({ cost: item.Cost, price: item.Price, vat: lists.itemTerms?.find((t) => t.Item === item.id)?.Vat ?? 'Vatable', chargesVat: Boolean(item.TrackStock) && !noVat?.has(item.id) }, taxNow(lists.taxSetting));
