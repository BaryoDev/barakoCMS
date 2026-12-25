// The figures of the two till reports. Both add up the same lines, so a day in one is that day in the other.
import { dec, sum } from '../../../shell/kit.mjs';
import { saysVat } from '../../hotel/reports/reading.mjs';
import { byId, listAll } from '../../inventory/commands/common.mjs';
import { cashierName, figures, group, soldIn, typedBy, vatSummary } from '../reports/sales.mjs';
import { dayReport } from '../reports.mjs';
import { itemsIn, seesShop, staffOf } from './common.mjs';
import { salesOf } from './sale-data.mjs';

/** What goods cost before any discount, after returns. A returned line holds only what was given back, so its discount is added to it. */
const beforeDiscount = (lines) => { const v = vatSummary(lines); return dec(v.total).add(dec(v.statutoryDiscount)).add(dec(v.otherDiscount)).add(dec(v.lessVat)); };
const countOf = (lines) => new Set(lines.filter((l) => l.sale.Kind !== 'Return').map((l) => l.Sale)).size;

function row(lines) {
  const v = vatSummary(lines);
  return { ...figures(lines), gross: beforeDiscount(lines), less: dec(v.statutoryDiscount).add(dec(v.otherDiscount)).add(dec(v.lessVat)), sales: countOf(lines), items: itemsIn(lines), noCost: lines.some((l) => dec(l.Cost || 0).isZero()) };
}

/** { date, cashier }. With a cashier every figure is of that cashier's sales only. `cash` is of all the drawers, so then it is null. */
export async function tillDay(store, { date, cashier }) {
  const range = { from: date, to: date };
  const [sold, list, day, staff] = await Promise.all([soldIn(store, range), salesOf(store, range), dayReport(store, { date }), listAll(store, 'staff')]);
  const own = (sale) => !cashier || sale.Cashier === cashier;
  const lines = sold.lines.filter((l) => own(l.sale));
  const sales = list.rows.filter(own);
  const counted = sales.filter((s) => ['Completed', 'Returned'].includes(s.state));
  const voided = sales.filter((s) => s.state === 'Voided');
  const ways = new Map();
  for (const { name, amount } of counted.flatMap((s) => s.paid)) ways.set(name, (ways.get(name) ?? dec(0)).add(amount));
  const all = row(lines);
  const rest = dec(all.total).sub(sum([...ways.values()]));
  const name = byId(staff).get(cashier)?.Name;
  return {
    date, cashier: name ?? null, ...all, vatSummary: vatSummary(lines), saysVat: day.saysVat, cash: cashier ? null : day.cash, ways: [...ways], rest, returns: counted.filter((s) => s.Kind === 'Return').length,
    voided: { count: voided.length, amount: sum(voided.map((s) => s.total)) }, shifts: day.drawers.filter((d) => !name || d.cashier === name), collected: cashier ? null : day.account.collected, capped: Boolean(sold.capped || list.capped || day.capped),
  };
}

/** The day as somebody may see it: a cashier gets only their own sales and drawer, without what the goods cost. `isOwn` says so, and `isLinked` whether they are known at all. */
export async function dayFor(store, user, { date, cashier }) {
  if (seesShop(user)) return { ...await tillDay(store, { date, cashier }), isOwn: false, isLinked: true };
  const me = staffOf((await listAll(store, 'staff')), user);
  if (!me) return { isOwn: true, isLinked: false };
  const { cost, profit, margin, noCost, ...own } = await tillDay(store, { date, cashier: me.id });
  return { ...own, isOwn: true, isLinked: true };
}

const unit = (line) => dec(line.Qty).mul(dec(line.Factor));

export async function tillSales(store, range) {
  const [sold, list, staff, items, categories, levels] = await Promise.all([soldIn(store, range), salesOf(store, range), listAll(store, 'staff'), listAll(store, 'item'), listAll(store, 'itemCategory'), store.can('read', 'stockLevel') ? listAll(store, 'stockLevel') : null]);
  const [goods, kinds] = [byId(items), byId(categories)];
  const by = (keyOf, describe) => group(sold.lines, keyOf).map(([key, lines]) => ({ id: key, ...describe(key, lines), ...row(lines) }));
  const paid = list.rows.filter((s) => ['Completed', 'Returned'].includes(s.state)).flatMap((s) => {
    const rest = s.total.sub(sum(s.paid.map((p) => p.amount)));
    return [...s.paid, ...(rest.isZero() ? [] : [{ name: 'Paid earlier as deposits', amount: rest }])].map((p) => ({ ...p, cashier: s.cashier }));
  });
  const methods = group(paid, (p) => p.name).flatMap(([name, ofMethod]) => [
    ...group(ofMethod, (p) => p.cashier).map(([cashier, own]) => ({ id: `${name}|${cashier}`, method: name, cashier, count: own.length, amount: sum(own.map((p) => p.amount)) })),
    { id: name, method: `${name}, all cashiers`, cashier: '', isSubtotal: true, count: ofMethod.length, amount: sum(ofMethod.map((p) => p.amount)) },
  ]);
  return {
    all: row(sold.lines), saysVat: await saysVat(store, range, sold.lines), methods, capped: Boolean(sold.capped || list.capped),
    cashiers: by((l) => `${l.sale.Cashier}|${typedBy(staff, l.sale)}`, (key, [{ sale }]) => ({ name: cashierName(staff, sale) || 'Unknown' })), days: by((l) => l.BusinessDate, (date) => ({ date })),
    items: by((l) => l.Item, (id, lines) => {
      const item = goods.get(id);
      return { code: item?.Code ?? '', name: item?.Name ?? lines[0].Description, category: kinds.get(item?.Category)?.Name ?? '', unit: item?.Unit ?? '', qty: sum(lines.map(unit)), onHand: item?.TrackStock && levels ? sum(levels.filter((s) => s.Item === id).map((s) => s.Balance)) : null };
    }),
  };
}
