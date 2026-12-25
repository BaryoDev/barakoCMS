// A turn is asked for and taken in one save, so nobody ever sees one that is only asked for. One that can be seen was sent by hand and never taken,
// and it would hold up its bill or drawer for everybody. The next person who needs that turn drops it and goes on.
import { lower } from './package.mjs';

const HELD_UP = /^The rule 'OneTurnPer(Bill|Shift)' on 'turn' allows one entry per value/i;

/** Whether turns were in the way of these steps and are gone now, so that they may be sent again. */
export async function dropLeftTurns(store, steps, error) {
  const field = error?.status === 409 && HELD_UP.exec(error.message)?.[1];
  if (!field) return false;
  const wanted = steps.filter((step) => lower(step.contentType) === 'turn' && step.data?.[field]).map((step) => step.data[field]);
  const left = (await Promise.all(wanted.map((id) => store.list('turn', { where: { [field]: id }, state: 'Asked' })))).flat();
  // Somebody else may be dropping the same one, which is as good.
  const dropped = await Promise.allSettled(left.map(({ id }) => store.batch([{ op: 'transition', id, transition: 'Drop' }], { key: crypto.randomUUID() })));
  return dropped.length > 0;
}
