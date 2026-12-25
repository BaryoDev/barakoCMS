// Keeps the sums at the end of the last month, so that ten years are not added up again every time somebody looks. Nobody waits for it and nothing depends
// on it: a sum that is not kept is worked out from the entries.
import { addDays, monthStart } from '../../shell/dates.mjs';
import { useEffect } from '../../shell/kit.mjs';

const KEEPERS = [
  async () => (await import('../books/ledger.mjs')).keepJournal,
  async () => (await import('../inventory/ledger.mjs')).keepStock,
  async () => (await import('../inventory/receipt-totals.mjs')).keepReceiptTotals,
  async () => (await import('../pos/on-account.mjs')).keepTillAccounts,
  async () => (await import('../construction/reports/cost-sums.mjs')).keepProjectCosts,
];
const COUNTED = ['keptBalance', 'journal', 'stockMove', 'saleLine', 'receiptLine', 'payment', 'projectCost', 'folioLine'];
const running = new WeakMap();
const known = new WeakSet();

/** A server may run fewer parts than this program carries, and refuses a question about the days of a type it does not have. Asked for any entry first, it says there is none. */
async function askWhatIsThere(store) {
  if (known.has(store)) return;
  await Promise.all(COUNTED.filter((type) => store.definition(type) && store.can('read', type)).map((type) => store.list(type, { limit: 1 })));
  known.add(store);
}

async function keepAll(store, ctx, day) {
  const until = addDays(monthStart(day), -1);
  await askWhatIsThere(store);
  // One after another, because somebody is working while this goes on.
  for (const load of KEEPERS) {
    try {
      await (await load())(store, ctx, until);
    } catch (error) {
      if (!error.offline) console.warn(`A sum was not kept: ${error.message}`);
    }
  }
  if (store.definition('booking')) await (await import('../hotel/commands/posting.mjs')).keepSums(store, ctx, day);
}

/** Keeps every sum at the end of the month before `day` that is not kept yet. It never fails. */
export function keepBalances(store, ctx, day = ctx.businessDate) {
  if (!store.can('create', 'keptBalance') || store.status?.online === false) return Promise.resolve();
  if (!running.has(store)) running.set(store, keepAll(store, ctx, day).catch(() => {}).finally(() => running.delete(store)));
  return running.get(store);
}

/** For a screen that adds up many years: once it shows its figures, they are kept for the next time. */
export function useKeeping(store, ctx, isReady) {
  useEffect(() => { if (isReady) keepBalances(store, ctx); }, [store, Boolean(isReady)]);
}
