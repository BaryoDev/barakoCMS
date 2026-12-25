// What the tests of the books and of construction share: a store on the package as it is written now, and short ways to run commands.
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
import { buildPackages, readParts } from '../tools/build-package.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { run } from '../web/engine/run.mjs';
import { inBooksTurn } from '../web/parts/shared/turns.mjs';
import { setUpChart } from '../web/parts/books/commands.mjs';

const { files } = buildPackages(readParts(fileURLToPath(new URL('../package/parts', import.meta.url))));
export const packageDocument = JSON.parse(files['construction.json']);
export const selfTransitions = JSON.parse(files['self-transitions.json']);

/** Tax settings, each { from, registered, rate }, in the order they start. Each one ends on the day the next one starts. */
export const taxSettings = (list) => list.map(({ from, registered = true, rate = 0.12 }, index) => ({
  op: 'create', contentType: 'taxSetting', id: crypto.randomUUID(),
  data: { EffectiveFrom: from, ReplacedOn: list[index + 1]?.from, VatRegistered: registered, VatRate: rate, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' },
}));

/** { store, at(date), do(command, input) }: `at` sets the business date of what follows. It is registered for VAT unless `tax` says otherwise. */
export async function newBusiness({ date = '2026-03-10', roles = ['Owner'], chart = true, tax = [{ from: '2020-01-01' }] } = {}) {
  const user = { id: crypto.randomUUID(), name: 'Tester', roles };
  const store = new LocalStore(packageDocument, { user, selfTransitions, timeZone: 'Asia/Manila', clock: () => new Date(`${business.ctx.businessDate}T04:00:00Z`) });
  const business = driver(store, { date, user });
  await store.batch([{ op: 'create', contentType: 'staff', id: crypto.randomUUID(), data: { Name: user.name, Position: roles[0], UserId: user.id } }, ...taxSettings(tax)]);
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
    /** What the command answers, sent the way the screens send it. */
    async do(command, input = {}) {
      return (await run(store, command, input, ctx)).result;
    },
  };
}

/** Steps written by hand, with the turn that everything in the books needs. Without it each would be refused for that alone. */
export const inBooks = (steps) => (steps.some(({ contentType }) => ['journal', 'periodClose'].includes(contentType)) && !steps.some(({ data }) => data?.Bill === 'books')
  ? inBooksTurn({ id: () => crypto.randomUUID() }, steps) : steps);

/** The store itself refuses it, whatever a command would have said first. */
export async function refusedByStore(store, steps, status, message) {
  await assert.rejects(() => store.batch(inBooks(steps), { key: crypto.randomUUID() }), (error) => {
    assert.equal(error.status, status, error.message);
    assert.match(error.message, message);
    return true;
  });
}

export const journalOf = (lines, { date = '2026-03-10', key = `manual:${crypto.randomUUID()}`, origin = 'Manual' } = {}) => ({
  op: 'create', contentType: 'journal', id: crypto.randomUUID(),
  data: { BusinessDate: date, Period: date.slice(0, 7), Key: key, Origin: origin, Description: 'Test', Lines: lines.map(([Account, Debit, Credit, more]) => ({ Account, Debit, Credit, ...more })) },
});
