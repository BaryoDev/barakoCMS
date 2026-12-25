import { acceptEstimate, createEstimate, createProject, sendEstimate } from '../web/parts/construction/commands.mjs';

/** 100 x 1,120.00 and 50 x 2,240.00, VAT inside: a contract of 224,000.00 that divides evenly. */
export const PLAIN_ITEMS = [
  { itemNo: 'A', division: 'Site works', description: 'Fill', unit: 'cu m', qty: 100, material: 1000 },
  { itemNo: 'B', division: 'Masonry', description: 'Wall', unit: 'sq m', qty: 50, material: 1200, labour: 800 },
];

// The tax setting each estimate was priced with, for the raw entries below.
const taxOf = new Map();

export async function signedProject(business, { items = PLAIN_ITEMS, terms = { retentionRate: 0.1, advanceRate: 0.15 }, rates = { vatRate: 0.12 } } = {}) {
  const { id: project } = await business.do(createProject, { name: 'Sample house', customer: { LastName: 'Dela Cruz', FirstName: 'Juan' } });
  const estimate = await business.do(createEstimate, { project, items, ...rates });
  const { TaxSetting } = (await business.store.get(estimate.id)).data;
  taxOf.set(estimate.id, TaxSetting);
  await business.do(sendEstimate, { estimate: estimate.id });
  await business.do(acceptEstimate, { estimate: estimate.id, ...terms });
  return { project, estimate: estimate.id, items: estimate.items, tax: TaxSetting };
}

/** Who is owed for what these tests buy on account: the id of one supplier, added the first time. */
export async function hardware(store) {
  const [known] = await store.list('supplier', { where: { Name: 'Hardware' } });
  if (known) return known.id;
  const id = crypto.randomUUID();
  await store.batch([{ op: 'create', contentType: 'supplier', id, data: { Name: 'Hardware', TermsDays: 30 } }]);
  return id;
}

export async function approvedVariation(business, project, items) {
  const estimate = await business.do(createEstimate, { project, kind: 'Variation', items });
  await business.do(sendEstimate, { estimate: estimate.id });
  await business.do(acceptEstimate, { estimate: estimate.id });
  return { estimate: estimate.id, items: estimate.items };
}

/** A raw entry, as a program that skips the commands would send it. */
export const rawEntry = (project, seq, data, date = '2026-03-10') => ({
  op: 'create', contentType: 'projectEntry', id: crypto.randomUUID(),
  data: { Project: project, Seq: seq, BusinessDate: date, Period: date.slice(0, 7), Description: 'Raw', ...data },
});

/** A progress billing of whole items of one estimate: [[item, contract amount, percent]]. */
export function rawProgress(project, seq, estimate, lines, previous, more = {}) {
  const progress = lines.map(([Item, Base, Percent]) => ({ Item, Estimate: estimate, Percent, Base, Amount: (Base * Percent) / 100 }));
  const toDate = progress.reduce((sum, line) => sum + line.Amount, 0);
  return rawEntry(project, seq, { Kind: 'Progress', Progress: progress, GrossToDate: toDate, PreviousGross: previous, RetentionRate: 0.1, VatRate: 0.12, TaxSetting: taxOf.get(estimate), Recovery: 0, ...more });
}
