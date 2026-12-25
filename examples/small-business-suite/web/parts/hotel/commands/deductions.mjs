// A deduction takes back part of what was charged, so the same share of it is free of VAT: that of the charge it names, or of all the charges
// of the bill together. ExemptBack holds that part, below zero like the deduction itself. The store checks it.
import { dec, fail, isBlank, listAll, orZero, stored, sumOf } from './common.mjs';
import { linesOf } from './history.mjs';
import { replacement, standing, undoLine } from './lines.mjs';

export const isDeduction = (line) => line.Kind === 'Deduction';
const isNewLine = (step) => step.op === 'create' && step.contentType === 'folioLine' && dec(step.data.Qty).cmp(0) > 0;
// Of all the charges together, one without a VAT rate has nothing to say about VAT: it is from the till, or from when the business was not registered.
const hasRate = (line) => dec(line.VatRate).cmp(0) > 0;

function exemptPart(line, charges, isNamed) {
  const taken = dec(line.VatRate).isZero() ? [] : charges.filter((one) => !isDeduction(one));
  const free = sumOf(taken, 'ExemptSales');
  const all = free.add(sumOf(isNamed ? taken : taken.filter(hasRate), 'TaxBase'));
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

/** The part free of VAT for a deduction on this bill. One whose charge is gone keeps the share it had. */
export function vatShare(folio, line, had) {
  const charges = standing(folio.lines);
  if (isBlank(line.TakenFrom)) return { ExemptBack: exemptPart(line, charges) };
  const named = charges.filter((one) => one.id === line.TakenFrom);
  if (named.length > 0 || !had) return { ExemptBack: exemptPart(line, named, true) };
  return { ExemptBack: stored(orZero(had.ExemptBack).mul(line.Qty).mul(line.UnitPrice).div(had.Gross).round(2)) };
}

const VAT_CHOICE = ['RemovesVat', 'People', 'Entitled'];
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
    if (!isNamed(line) && orZero(line.ExemptBack).eq(share.ExemptBack)) continue;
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
