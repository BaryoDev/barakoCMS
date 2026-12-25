// A deduction takes back part of what was charged, so it has the VAT and the service charge of that: of the charge it names, or of the charges of the
// bill, with one line for each setting of rates they were made under. The same share of it is free of VAT. ExemptBack holds that part, below zero like
// the deduction itself. The store checks all of it.
import { dec, fail, isBlank, listAll, orZero, stored, sumOf } from './common.mjs';
import { linesOf } from './history.mjs';
import { TAX_FIELDS, replacement, standing, undoLine } from './lines.mjs';

export const isDeduction = (line) => line.Kind === 'Deduction';
const isNewLine = (step) => step.op === 'create' && step.contentType === 'folioLine' && dec(step.data.Qty).cmp(0) > 0;
// Of all the charges together, one without a VAT rate has nothing to say about VAT: it is from the till, or from when the business was not registered.
const hasRate = (line) => dec(line.VatRate).cmp(0) > 0;

/** What a charge comes to before the service charge, at the price that was asked. */
const worth = (line) => orZero(line.ExemptSales).add(orZero(line.TaxBase));
const ratesOf = (line) => Object.fromEntries(TAX_FIELDS.map((name) => [name, line[name] ?? null]));

/** The charges of a bill by the setting of rates they were made under, the largest first. A sale of the till has its VAT there. */
function bySetting(charges) {
  const groups = new Map();
  for (const one of charges) if (!isDeduction(one) && !one.Sale && !isBlank(one.TaxSetting)) groups.set(one.TaxSetting, [...(groups.get(one.TaxSetting) ?? []), one]);
  return [...groups.values()].map((lines) => ({ lines, rates: ratesOf(lines[0]), worth: sumOf(lines, worth) })).filter((group) => group.worth.cmp(0) > 0)
    .sort((a, b) => b.worth.cmp(a.worth));
}

/** A deduction from the whole bill, divided over the rates its charges have. */
export function dividedOver(folio, line) {
  const groups = bySetting(standing(folio.lines));
  if (groups.length < 2) return [{ ...line, ...groups[0]?.rates }];
  const all = sumOf(groups, 'worth');
  const whole = dec(line.Qty).mul(line.UnitPrice).round(2);
  const parts = groups.map((group) => whole.mul(group.worth).div(all).round(2));
  parts[0] = whole.sub(sumOf(parts.slice(1), (part) => part));
  return groups.map((group, i) => ({ ...line, ...group.rates, Qty: 1, UnitPrice: stored(parts[i]) })).filter((part) => part.UnitPrice !== 0);
}

function exemptPart(line, charges, isNamed) {
  const taken = dec(line.VatRate).isZero() ? [] : charges.filter((one) => !isDeduction(one));
  const own = isNamed ? taken : taken.filter((one) => one.TaxSetting === line.TaxSetting && !worth(one).isZero());
  const from = own.length > 0 ? own : taken;
  const free = sumOf(from, 'ExemptSales');
  const all = free.add(sumOf(isNamed || own.length > 0 ? from : from.filter(hasRate), 'TaxBase'));
  return all.cmp(0) > 0 ? stored(dec(line.Qty).mul(line.UnitPrice).round(2).mul(free).div(all).round(2)) : 0;
}

/** The charge a deduction is taken from, when the clerk named one. */
export function chargeNamed(folio, id) {
  if (isBlank(id)) return {};
  const line = standing(folio.lines).find((one) => one.id === id && !isDeduction(one) && !one.Sale);
  return line ? { TakenFrom: line.id } : fail('Choose a charge of this bill that the deduction is taken from.', 'takenFrom');
}

/** The deductions made from these charges and not taken back yet. They go where their charge goes. */
export const madeFrom = (lines, charges) => standing(lines).filter((line) => isDeduction(line) && !line.Sale && !charges.includes(line) && charges.some((one) => one.id === line.TakenFrom));

/** The rates and the part free of VAT for a deduction on this bill. One whose charge is gone keeps the share it had. */
export function vatShare(folio, line, had) {
  const charges = standing(folio.lines);
  if (isBlank(line.TakenFrom)) {
    const groups = bySetting(charges);
    const rates = (groups.find((group) => group.rates.TaxSetting === line.TaxSetting) ?? groups[0])?.rates ?? ratesOf(line);
    return { ...rates, ExemptBack: exemptPart({ ...line, ...rates }, charges) };
  }
  const named = charges.filter((one) => one.id === line.TakenFrom);
  if (named.length > 0) return { ...ratesOf(named[0]), ExemptBack: exemptPart({ ...line, ...ratesOf(named[0]) }, named, true) };
  if (!had) return { ExemptBack: 0 };
  return { ExemptBack: stored(orZero(had.ExemptBack).mul(line.Qty).mul(line.UnitPrice).div(had.Gross).round(2)) };
}

const VAT_CHOICE = ['RemovesVat', 'People', 'Entitled', 'TaxSetting'];
const otherVat = (line, next) => VAT_CHOICE.some((name) => String(line[name] || '') !== String(next[name] || ''));

/**
 * The deductions taken from a charge follow it: a senior card that is shown late changes their VAT, and a charge that is taken off takes them with it,
 * because what is left would make the bill too low. { steps, change }
 */
export async function deductionsFollow(store, ctx, steps, reason) {
  const added = steps.filter((step) => isNewLine(step) && !isDeduction(step.data));
  const inPlace = new Map(added.filter((step) => step.data.Replaces).map((step) => [step.data.Replaces, step]));
  const gone = [...goneIn(steps)].map((id) => linesOf(ctx).get(id)).filter(Boolean);
  if (gone.length === 0) return { steps: [], change: dec(0) };
  const bills = [...new Set([...gone.map((line) => line.Booking), ...added.map((step) => step.data.Booking)])];
  const made = await Promise.all(bills.map((bill) => onBill(store, ctx, { bill, steps, added, inPlace, reason })));
  return { steps: made.flatMap((one) => one.steps), change: sumOf(made, 'change') };
}

const goneIn = (steps) => new Set(steps.map((step) => (step.op === 'transition' ? step.id : step.data.TakesBack)));

async function onBill(store, ctx, { bill, steps, added, inPlace, reason }) {
  const all = await listAll(store, 'folioLine', { where: { Booking: bill }, state: 'Posted' });
  const gone = goneIn(steps);
  const left = standing(all).filter((line) => !gone.has(line.id));
  const deductions = left.filter((line) => isDeduction(line) && !line.Sale);
  if (deductions.length === 0) return { steps: [], change: dec(0) };
  const isNamed = (line) => !isBlank(line.TakenFrom);
  const changed = [...inPlace].some(([id, step]) => step.data.Booking === bill && otherVat(linesOf(ctx).get(id) ?? {}, step.data));
  const priced = await Promise.all(added.filter((step) => step.data.Booking === bill).map((step) => priceOf(store, step)));
  const folio = { lines: [...left, ...priced] };
  const found = [];
  let change = dec(0);
  for (const line of deductions) {
    const now = inPlace.get(line.TakenFrom);
    if (isNamed(line) && gone.has(line.TakenFrom) && now?.data.Booking !== bill) {
      found.push(...undoLine(line, ctx, reason));
      change = change.sub(line.LineTotal);
      continue;
    }
    if (isNamed(line) ? !now : !changed) continue;
    const next = { ...line, TakenFrom: now?.id };
    const share = vatShare(folio, next, line);
    if (!isNamed(line) && line.TaxSetting === share.TaxSetting && orZero(line.ExemptBack).eq(share.ExemptBack)) continue;
    const step = replacement(line, ctx, { ...share, ...(now && { TakenFrom: now.id }) });
    found.push(...undoLine(line, ctx, reason), step);
    change = change.add((await priceOf(store, step)).LineTotal).sub(line.LineTotal);
  }
  return { steps: found, change };
}

async function priceOf(store, step) {
  const data = Object.fromEntries(Object.entries(step.data).filter(([, value]) => !isBlank(value)));
  return { ...data, ...await store.preview('folioLine', data), id: step.id };
}
