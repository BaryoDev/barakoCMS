// What projects bought on account: owed to a supplier until it is paid, like a delivery. A cost of an earlier edition may not say to whom.
import { whole } from '../../engine/whole.mjs';
import { CODES } from '../books/chart.mjs';
import { ZERO, amount, total } from '../books/ledger.mjs';

const LAST_DAY = '9999-12-31';
/** Entries that only a person writes to accounts payable. The others follow from deliveries, costs and payments. */
const BY_HAND = ['Opening', 'Manual', 'Cash'];
const sees = (store, type) => Boolean(store.definition(type)) && store.can('read', type);

/** The supplier named later for each cost that had none, by the id of the cost: { Supplier, DueDate }. */
async function namedLater(store, supplier) {
  if (!sees(store, 'costSupplier')) return new Map();
  return new Map((await whole(store, 'costSupplier', supplier ? { where: { Supplier: supplier } } : {})).map(({ data }) => [data.Cost, data]));
}

const withReversal = async (store, id) => [await store.get(id), ...await store.list('projectCost', { where: { Reverses: id } })];

/**
 * Every cost on account until the end of `date`, and what took it back, each { id, at, of, date, due, supplier, what, party, reference, project, amount }.
 * `of` is the cost it belongs to. Without a `supplier` it is that of all of them, and '' is the supplier nobody named.
 */
export async function costsOnAccount(store, { supplier, date = LAST_DAY } = {}) {
  if (!sees(store, 'projectCost')) return [];
  const [written, later] = await Promise.all([whole(store, 'projectCost', { where: { PaidFrom: 'Payable', ...(supplier && { Supplier: supplier }) } }), namedLater(store, supplier)]);
  const more = supplier ? (await Promise.all([...later.keys()].map((id) => withReversal(store, id)))).flat() : [];
  return [...written, ...more].filter(({ data }) => data.BusinessDate <= date).map(({ id, createdAt, data }) => {
    const of = data.Reverses ?? id;
    const named = data.Supplier ? data : later.get(of);
    return {
      id, at: createdAt, of, date: data.BusinessDate, due: named?.DueDate ?? data.BusinessDate, supplier: named?.Supplier ?? '', what: data.Description, party: data.Party ?? '',
      reference: data.Reference ?? '', project: data.Project, amount: amount(data.Paid),
    };
  });
}

/**
 * What was written to accounts payable by hand in a business with projects, such as the opening balance and a voucher that paid old bills: { id, at, date, what, amount },
 * below zero for what was paid. The books hold it, so without it the sum of all suppliers would not be theirs.
 */
export async function payableByHand(store, date = LAST_DAY) {
  if (!sees(store, 'project') || !sees(store, 'journal') || !((await store.list('project', { limit: 1 })).length > 0)) return [];
  const entries = (await Promise.all(BY_HAND.map((Origin) => whole(store, 'journal', { where: { Origin } })))).flat();
  return entries.filter(({ data }) => data.BusinessDate <= date).map(({ id, createdAt, data }) => {
    const lines = data.Lines.filter((line) => line.Account === CODES.payable);
    return { id, at: createdAt, date: data.BusinessDate, what: data.Description, amount: total(lines.map((line) => line.Credit)).sub(total(lines.map((line) => line.Debit))) };
  }).filter((row) => row.amount.cmp(ZERO) !== 0);
}

/** Who is owed for one cost on account: { name, due }, or null when nobody was named. */
export async function whoIsOwed(store, id) {
  const cost = await store.get(id);
  const [named] = cost.data.Supplier ? [cost] : sees(store, 'costSupplier') ? await store.list('costSupplier', { where: { Cost: id } }) : [];
  return named ? { name: (await store.get(named.data.Supplier))?.data.Name ?? '', due: named.data.DueDate } : null;
}
