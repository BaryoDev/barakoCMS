// The few entries of a long list that are still in their first state: open shifts, reserved bookings. A store cannot be asked for a state, and reading
// all entries of all years to find three is slow and one day refused. Whatever left the state has a mark, so it can be counted, and the ones that
// are left are nearly always among the newest.
import { CutOff } from './package.mjs';
import { countOf } from './whole.mjs';

const [FIRST, MORE, MOST] = [100, 4, 100_000];

/** The mark of a closed shift. */
export const CLOSED_SHIFT = [{ ClosedAt: { gte: '1990-01-01' } }];

/** How many entries have none of the marks. `ended` is a list of conditions, and an entry that left the state meets exactly one of them. */
export async function countStillIn(store, type, { where = {}, ended }) {
  const [all, ...left] = await Promise.all([{}, ...ended].map((mark) => countOf(store, type, { ...where, ...mark })));
  return left.reduce((rest, count) => rest - count, all);
}

/** Every entry in `state`, newest first, none missing however old it is. Without a connection it is those that this device holds. */
export async function stillIn(store, type, { where = {}, state, ended }) {
  let wanted = null;
  for (let limit = FIRST; ; limit *= MORE) {
    const read = await store.list(type, { where, limit });
    if (read.fromDevice) return store.list(type, { where, state, limit: MOST });
    const found = read.filter((entry) => entry.state === state);
    if (!read.capped) return found;
    wanted ??= await countStillIn(store, type, { where, ended });
    // What still waits to be sent is not in the count, which the server made.
    if (found.filter((entry) => !entry.pending).length >= wanted) return found;
    if (limit >= MOST) throw new CutOff();
  }
}
