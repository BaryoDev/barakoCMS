// Long lists, read whole. A store refuses a list that is longer than it reads at once, so nobody adds up a part of it by mistake. Here such a list
// is read in pieces, day by day where it must be, and refused only when it is longer than anybody would wait for.
import { CutOff } from './package.mjs';
import { withTotals } from './local-store.mjs';

/** Pages of a hundred, some side by side: about a minute from a server on the internet. */
export const MOST = 60_000;
const [FIRST_DAY, LAST_DAY] = ['1900-01-01', '2199-12-31'];
const DAY = 864e5;
const asDay = (time) => new Date(time).toISOString().slice(0, 10);
const timeOf = (day) => Date.parse(`${day}T00:00:00Z`);

/** How many entries there are, asked without reading them. Every condition must be one the server decides: a value the field holds, five at most. */
export const countOf = async (store, type, where = {}) => (await store.list(type, { where, limit: 1 })).total;

/**
 * Every entry that fits, newest first, like store.list. A type with a day is read in pieces of days, another one page after page. More than `most` is
 * refused with what can be done about it.
 * An entry saved meanwhile may be missing, as it may be from any list.
 */
export async function whole(store, type, { where = {}, state } = {}, { by = 'BusinessDate', most = MOST } = {}) {
  const query = state === undefined ? { where } : { where, state };
  try {
    return await store.list(type, query);
  } catch (error) {
    if (!error.cutOff || error.onDevice) throw error;
  }
  if (!store.definition(type)?.fields.some(({ name }) => name === by)) return store.list(type, { ...query, upTo: most });
  const { [by]: day, ...others } = where;
  if (typeof day === 'string') return store.list(type, { ...query, upTo: most });
  const total = await countOf(store, type, where);
  if (total > most) throw new CutOff(day?.gte < day?.lte ? 'There are too many entries on these days to add up. Choose fewer days.' : undefined);
  // One without a day would be in none of the pieces.
  if (!day && await countOf(store, type, { ...others, [by]: { gte: FIRST_DAY } }) < total) return store.list(type, { ...query, upTo: most });
  // Half open, so that a day holds every moment of it where the field has the time as well.
  const { lte, ...asked } = day ?? {};
  const next = lte < LAST_DAY && asDay(timeOf(lte.slice(0, 10)) + DAY);
  const piece = (days) => ({ ...query, where: { [by]: { ...asked, ...days }, ...others } });
  const inHalves = async (days) => {
    const [from, to] = [days.gte ?? asked.gte ?? FIRST_DAY, days.lt ?? LAST_DAY].map((text) => timeOf(text.slice(0, 10)));
    // One day, or all of it on days nobody can have: page after page then.
    if (to - from <= DAY) return store.list(type, { ...piece(days), upTo: most });
    const middle = asDay(from + Math.ceil((to - from) / DAY / 2) * DAY);
    const older = await read({ ...days, lt: middle });
    return [...await read({ ...days, gte: middle }), ...older];
  };
  const read = async (days) => {
    try {
      return await store.list(type, piece(days));
    } catch (error) {
      if (!error.cutOff || error.onDevice) throw error;
      return inHalves(days);
    }
  };
  const found = await inHalves(next ? { lt: next } : {});
  found.sort((a, b) => (a.createdAt < b.createdAt ? 1 : a.createdAt > b.createdAt ? -1 : 0));
  return withTotals(found, found.length);
}
