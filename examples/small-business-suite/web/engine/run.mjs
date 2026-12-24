// Runs a command: it builds the steps, the store keeps all of them or none.
//
//   const { result, key, queued } = await run(store, checkIn, input, ctx)

import { StoreError } from './package.mjs';

export async function run(store, command, input, ctx) {
  const { steps, key = ctx.id(), result = null } = await command(store, input, ctx);
  if (!Array.isArray(steps) || steps.length === 0) throw new StoreError(400, 'There is nothing to save.');
  const answer = await store.batch(steps, { key });
  return { result, key, steps: answer.steps, queued: answer.queued === true };
}
