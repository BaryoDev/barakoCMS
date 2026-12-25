// A turn is asked for, taken and done in one save, so nobody ever sees one that is only asked for or still held. One that can be seen was sent by hand.
// It holds up its bill or drawer for everybody. One that was only asked for is dropped by the next person who needs the turn. One that is held let its
// writer go past the others, so only the owner or a supervisor clears it.
import { lower } from './package.mjs';

const HELD_UP = /^The rule 'OneTurnPer(Bill|Shift)' on 'turn' allows one entry per value/i;
const LEFT_HELD = /^Somebody left a change on this bill or shift half done/;

const leftOn = async (store, steps, fields, state) => {
  const wanted = steps.filter((step) => lower(step.contentType) === 'turn').flatMap(({ data }) => fields.filter((field) => data?.[field]).map((field) => ({ [field]: data[field] })));
  return (await Promise.all(wanted.map((where) => store.list('turn', { where, state })))).flat();
};

/** Whether turns were in the way of these steps and are gone now, so that they may be sent again. */
export async function dropLeftTurns(store, steps, error) {
  const field = error?.status === 409 && HELD_UP.exec(error.message)?.[1];
  const isHeld = !field && LEFT_HELD.test(error?.message ?? '');
  if (!field && !isHeld) return false;
  const left = isHeld ? await leftOn(store, steps, ['Bill', 'Shift'], 'Held') : await leftOn(store, steps, [field], 'Asked');
  const move = isHeld ? 'Clear' : 'Drop';
  // Somebody else may be ending the same one, which is as good.
  const ended = await Promise.allSettled(left.map(({ id }) => store.batch([{ op: 'transition', id, transition: move }], { key: crypto.randomUUID() })));
  return isHeld ? ended.some(({ status }) => status === 'fulfilled') : ended.length > 0;
}
