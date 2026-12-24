// What run() does when somebody else was a moment earlier, and the words a person sees when it cannot be saved.
import test from 'node:test';
import assert from 'node:assert/strict';
import { StoreError } from '../web/engine/package.mjs';
import { run } from '../web/engine/run.mjs';
import { mayFitIn, takenWords } from '../web/engine/taken.mjs';
import { inTurn, turnsOf } from '../web/parts/shared/turns.mjs';
import { Hotel, day, packageDocument } from './hotel-helper.mjs';

const TURN = 'Somebody else changed this at the same moment. Look at it again.';
const taken = (rule) => `The rule '${rule}' on 'roomnight' allows one entry per value, and another entry already has it.`;
const command = async (store, input, ctx) => ({ steps: [{ op: 'create', contentType: 'note', id: ctx.id(), data: {} }] });

/** Runs a command against a store that refuses with these answers first. Gives the ids it was asked to save and how it ended. */
async function tried(...refusals) {
  const saved = [];
  const store = { batch: async ([{ id }]) => {
    saved.push(id);
    const [status, message] = refusals.shift() ?? [];
    if (status) throw new StoreError(status, message);
    return { steps: [] };
  } };
  let count = 0;
  const ended = await run(store, command, {}, { id: () => `id-${++count}` }).then(() => 'saved', (error) => error.message);
  return { saved, ended };
}

test('A save that came a moment too late is worked out again with new ids', async () => {
  const late = [[422, TURN], [409, "Another write of the same values under the rule 'OneTurnPerBill' on 'turn' has not finished. Try again shortly."], [409, 'Entry 1 was changed by another writer.'], [409, taken('OneGuestPerRoomNight')]];
  assert.equal(late.length, 4);
  for (const refusal of late) {
    const { saved, ended } = await tried(refusal);
    assert.equal(ended, 'saved', refusal[1]);
    assert.equal(new Set(saved).size, 2);
  }
});

test('Anything else is refused at once, and a batch that may still be kept is never sent as a new one', async () => {
  for (const refusal of [[422, 'This bill is not settled.'], [409, 'A request with this Idempotency-Key is already in progress.'], [503, TURN], [409, taken('OneCode')]]) assert.equal((await tried(refusal)).saved.length, 1, refusal[1]);
});

test('After six tries the person is told in plain words, without the name of a rule', async () => {
  const { saved, ended } = await tried(...Array(9).fill([409, taken('OneGuestPerRoomNight')]));
  assert.equal(saved.length, 6);
  assert.equal(ended, 'That room was just taken for one of these nights. Choose another room or other days.');
  assert.match((await tried(...Array(9).fill([422, TURN]))).ended, /^Others are saving on the same record/);
});

test('Every rule of the package that allows a value once has words of its own', () => {
  const rules = Object.values(packageDocument.contentTypes).flatMap((type) => (type.uniqueness ?? []).map((rule) => rule.name));
  assert.ok(rules.length > 20);
  for (const rule of rules) assert.doesNotMatch(takenWords(taken(rule)), /rule|allows one|'/);
  assert.ok(!mayFitIn(taken('OneName')) && mayFitIn(taken('OneGuestPerRoomNight')));
  assert.equal(takenWords('This bill is not settled.'), null);
});

test('Two bookings of the last room at once: the second reads again and is told that the room is taken', async () => {
  const hotel = await Hotel.open();
  const both = await Promise.allSettled([1, 2].map(() => hotel.book({ from: 4, nights: 2 })));
  assert.deepEqual(both.map((one) => one.status).sort(), ['fulfilled', 'rejected']);
  const { reason } = both.find((one) => one.status === 'rejected');
  assert.doesNotMatch(reason.message, /rule|OneGuest/);
  assert.equal((await hotel.store.list('roomNight', { where: { Night: day(4) }, state: 'Held' })).length, 1);
});

test('A bill is said to have changed only when the server itself was asked', async () => {
  const list = (more, first = {}) => ({ list: async () => Object.assign([first], { total: 3 }, more) });
  assert.equal(await turnsOf(list(), 'b'), 3);
  assert.equal(await turnsOf(list({ fromDevice: true }), 'b'), undefined);
  assert.equal(await turnsOf(list({}, { pending: true }), 'b'), undefined);
});

test('Bills come before shifts, each in order, and the last bill shares its turn with the first shift', () => {
  let count = 0;
  const steps = inTurn({ id: () => `t${++count}` }, { bills: ['b2', 'b1', 'b2', null], shifts: ['s2', 's1'] }, [{ op: 'work' }], new Map([['b1', 4]]));
  assert.deepEqual(steps.map((step) => step.data?.Bill ?? step.data?.Shift ?? step.transition ?? step.op), ['b1', 'b2', 's2', 'Take', 'Take', 'Take', 'work', 'Done', 'Done', 'Done']);
  assert.deepEqual([steps[0].data.After, steps[1].data.Shift], [4, 's1']);
  assert.deepEqual(inTurn({}, {}, []), []);
});
