// Runs a command: it builds the steps, the store keeps all of them or none.
//
//   const { result, key, queued, nothing } = await run(store, checkIn, input, ctx)
//
// `behind` is there when it waits on this device for an earlier entry that the server refused.
// `nothing` is true when there was nothing new to keep, such as a day already posted to the books.
//
// When somebody else was a moment earlier the store keeps nothing, so the command runs again: it reads what the other one saved and either
// fits in or says in words why it no longer can. It is given new ids; ctx.again(), where there is one, is told to forget the old ones.

import { StoreError } from './package.mjs';
import { mayFitIn, takenWords } from './taken.mjs';
import { dropLeftTurns } from './left-turns.mjs';

const TRIES = 6;
// Only answers that say the batch was refused. An Idempotency-Key that is still in progress is another matter: that batch may yet be kept.
const TOO_EARLY = /was changed by another writer|has not finished\. Try again|Somebody else changed this at the same moment/;
const BUSY = 'Others are saving on the same record at this moment. Nothing of yours was kept. Wait a little, then try again.';
const wait = (ms) => new Promise((resolve) => { setTimeout(resolve, ms); });

export async function run(store, command, input, ctx) {
  for (let count = 1; ; count++) {
    const { steps, key = ctx.id(), result = null } = await command(store, input, ctx);
    if (!Array.isArray(steps)) throw new StoreError(400, 'There is nothing to save.');
    if (steps.length === 0) return { result, key, steps, queued: false, nothing: true };
    try {
      const answer = await store.batch(steps, { key });
      return { result, key, steps: answer.steps, queued: answer.queued === true, ...(answer.behind && { behind: true }) };
    } catch (error) {
      if (count === TRIES || !(await dropLeftTurns(store, steps, error) || mayRunAgain(error))) throw inWords(error);
      ctx.again?.();
      await wait(Math.random() * 100 * count);
    }
  }
}

const mayRunAgain = ({ name, status, message = '' }) => name === 'StoreError' && [409, 422].includes(status) && (TOO_EARLY.test(message) || mayFitIn(message));

/** A refusal that names a rule of the program is said in words. Everything else is already written for the person who reads it. */
function inWords(error) {
  const words = takenWords(error?.message) ?? (TOO_EARLY.test(error?.message) ? BUSY : null);
  return words && error.name === 'StoreError' ? new StoreError(error.status, words, { step: error.step, cause: error }) : error;
}
