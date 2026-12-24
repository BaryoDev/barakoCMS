// What the tests of the books and of construction share: a store on the package as it is written now, and short ways to run commands.
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
import { buildPackages, readParts } from '../tools/build-package.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { run } from '../web/engine/run.mjs';
import { setUpChart } from '../web/parts/books/commands.mjs';

const { files } = buildPackages(readParts(fileURLToPath(new URL('../package/parts', import.meta.url))));
export const packageDocument = JSON.parse(files['construction.json']);
export const selfTransitions = JSON.parse(files['self-transitions.json']);

/** { store, at(date), do(command, input) }: `at` sets the business date of what follows. */
export async function newBusiness({ date = '2026-03-10', roles = ['Owner'], chart = true } = {}) {
  const user = { id: crypto.randomUUID(), name: 'Tester', roles };
  const store = new LocalStore(packageDocument, { user, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${business.ctx.businessDate}T04:00:00Z`) });
  const business = driver(store, { date, user });
  if (chart) await business.do(setUpChart, {});
  return business;
}

export function driver(store, { date, user }) {
  const ctx = { now: new Date(`${date}T04:00:00Z`), businessDate: date, user, shift: null, settings: {}, id: () => crypto.randomUUID() };
  return {
    store, ctx,
    at(day) {
      ctx.businessDate = day;
      ctx.now = new Date(`${day}T04:00:00Z`);
      return this;
    },
    /** What the command answers. A command with nothing to post is not sent: the engine refuses an empty batch. */
    async do(command, input = {}) {
      const built = await command(store, input, ctx);
      return built.steps.length === 0 ? built.result : (await run(store, () => built, input, ctx)).result;
    },
  };
}

/** The store itself refuses it, whatever a command would have said first. */
export async function refusedByStore(store, steps, status, message) {
  await assert.rejects(() => store.batch(steps, { key: crypto.randomUUID() }), (error) => {
    assert.equal(error.status, status, error.message);
    assert.match(error.message, message);
    return true;
  });
}

export const journalOf = (lines, { date = '2026-03-10', key = crypto.randomUUID(), origin = 'Manual' } = {}) => ({
  op: 'create', contentType: 'journal', id: crypto.randomUUID(),
  data: { BusinessDate: date, Period: date.slice(0, 7), Key: key, Origin: origin, Description: 'Test', Lines: lines.map(([Account, Debit, Credit, more]) => ({ Account, Debit, Credit, ...more })) },
});
