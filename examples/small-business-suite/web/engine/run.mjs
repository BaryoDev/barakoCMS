// Runs a command: it builds the steps, the store keeps all of them or none.
//
//   const { result, key, queued, nothing } = await run(store, checkIn, input, ctx)
//
// `nothing` is true when there was nothing new to keep, such as a day already posted to the books.

import { StoreError } from './package.mjs';

export async function run(store, command, input, ctx) {
  const { steps, key = ctx.id(), result = null } = await command(store, input, ctx);
  if (!Array.isArray(steps)) throw new StoreError(400, 'There is nothing to save.');
  if (steps.length === 0) return { result, key, steps, queued: false, nothing: true };
  const answer = await store.batch(steps, { key });
  return { result, key, steps: answer.steps, queued: answer.queued === true };
}
