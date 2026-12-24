import { dec } from '../../../shell/kit.mjs';

const blank = (x) => x === undefined || x === null || x === '';
export const number = (text) => { try { return blank(text) ? null : dec(String(text).replaceAll(',', '')); } catch { return null; } };

/** The tax row in force on the day, for telling the VAT inside a price. */
export const taxNow = (rows, day) => (rows ?? []).filter((t) => t.EffectiveFrom <= (day ?? '9999')).sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1))[0];

function withoutVat(price, vat, tax) {
  if (vat !== 'Vatable' || !tax?.VatRegistered || !tax.PricesIncludeVat) return price;
  return price.div(dec(1).add(dec(tax.VatRate)));
}

export const priceFrom = (cost, markup) => {
  const [c, m] = [number(cost), number(markup)];
  return c && m ? c.mul(dec(100).add(m)).div(100).toFixed(2) : null;
};
export const markupFrom = (cost, price) => {
  const [c, p] = [number(cost), number(price)];
  return c && p && !c.isZero() ? p.sub(c).div(c).mul(100).round(2).toString() : null;
};

/** What one unit earns: { markup, amount, percent }. Nothing is said while the cost or the price is not set. */
export function earned({ cost, price, vat }, tax) {
  const [c, p] = [number(cost), number(price)];
  if (!c || !p || c.isZero() || p.isZero()) return { markup: null, amount: null, percent: null };
  const net = withoutVat(p, vat, tax);
  return { markup: markupFrom(cost, price), amount: net.sub(c).round(2).toFixed(2), percent: net.sub(c).div(net).mul(100).round(1).toString() };
}

export const profitOf = (item, lists) => earned({ cost: item.Cost, price: item.Price, vat: lists.itemTerms?.find((t) => t.Item === item.id)?.Vat ?? 'Vatable' }, taxNow(lists.taxSetting));
