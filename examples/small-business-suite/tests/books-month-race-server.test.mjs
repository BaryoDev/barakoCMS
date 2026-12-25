// An entry and the close of its month, sent at the same moment to a running server. tests/access-helper.mjs says how to run this.
// The server needs books without an entry from before 2001, so run it before the other tests that write old days.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as books from '../web/parts/books/commands.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { run } from '../web/engine/run.mjs';
import { id, isLive, manilaToday, openBusiness } from './access-helper.mjs';

const ROUNDS = Number(process.env.ROUNDS ?? 40);
const live = { skip: isLive ? false : 'SUITE_SERVER is not set', timeout: 900000 };
const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });
const outcome = (sending) => sending.then(() => null, (error) => error.message);
const nextMonth = (month) => { const [year, number] = month.split('-').map(Number); return number === 12 ? `${year + 1}-01` : `${year}-${String(number + 1).padStart(2, '0')}`; };

test(`An entry and the close of its month at the same moment: none comes in after the close, ${ROUNDS} times`, live, async (t) => {
  const at = await openBusiness();
  const store = await at.storeOf('Bookkeeper');
  const other = await at.storeOf('Supervisor');
  const ctxOf = ({ user }) => ({ now: new Date(), businessDate: manilaToday(), user, settings: {}, id });
  const closed = async () => (await store.list('periodClose', { state: 'Closed' })).map(({ data }) => data.Period).sort();
  const held = async (Period) => (await store.list('journal', { where: { Period } })).length;
  let month = nextMonth((await closed()).at(-1) ?? '2000-12');
  const rounds = [];
  for (let count = 0; count < ROUNDS; count++, month = nextMonth(month)) {
    const lines = [{ account: CODES.supplies, debit: 100 }, { account: CODES.cash, credit: 100 }];
    const [entry, close] = await Promise.all([books.postEntry(other, { date: `${month}-15`, description: 'Water', lines }, ctxOf(other)), books.closeMonth(store, { period: month }, ctxOf(store))]);
    const late = (count % 8) * 5;
    const closing = wait(15).then(() => outcome(store.batch(close.steps, { key: close.key }))).then(async (refused) => ({ refused, seen: await held(month) }));
    const [notPosted, { refused: notClosed, seen }] = await Promise.all([outcome(wait(late).then(() => other.batch(entry.steps, { key: entry.key }))), closing]);
    rounds.push({ notPosted, notClosed, seen, after: await held(month) });
    if (notClosed) await run(store, books.closeMonth, { period: month }, ctxOf(store));
  }
  assert.equal(rounds.length, ROUNDS);
  const [posted, both] = [rounds.filter(({ notPosted }) => !notPosted).length, rounds.filter(({ notPosted, notClosed }) => !notPosted && !notClosed).length];
  const slipped = rounds.filter(({ notClosed, seen, after }) => !notClosed && after > seen).length;
  t.diagnostic(`both saved ${both}, of these the entry came in after the close ${slipped}; the entry was refused ${ROUNDS - posted} times`);
  // The entry can also be written in the moment between the close and the count of what it held, so the two may never pass together.
  assert.equal(both, 0, `${both} of ${ROUNDS} times both were saved, although each was made up without the other`);
  assert.equal(slipped, 0, `${slipped} of ${ROUNDS} times an entry came into a month that was closed already`);
  for (const { notPosted, notClosed } of rounds) {
    assert.ok(!notPosted || !notClosed, 'one of the two is always saved');
    if (notPosted) assert.match(notPosted, /is closed/);
    if (notClosed) assert.match(notClosed, /Somebody else changed this at the same moment/);
  }
});
