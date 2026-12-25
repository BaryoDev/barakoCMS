// Balances kept at the end of a day, so that a sum of ten years starts from the last of them and reads only what came after.
// They are a help, never the truth: nothing else depends on one, one that is missing or no longer fits is passed over, and everything is read again.
//
// `Of` says what was added up, `Until` is the last day in it, and `Counts` holds how many entries it was made from, by name. Entries are never taken
// away and what is voided stays voided, so counts only grow. When the same counts are found again, not one entry was added or voided since.
import { deepEqual } from '../../engine/validate.mjs';

const TYPE = 'keptBalance';
const ROWS_IN_PART = 1000;
const TRIES = 3;
/** So many entries are read to keep a sum for the first time. It is done in the background, and later only what is new is read. */
export const ONCE = 600_000;

const partsOf = (rows) => Array.from({ length: Math.ceil(rows.length / ROWS_IN_PART) }, (_, i) => rows.slice(i * ROWS_IN_PART, (i + 1) * ROWS_IN_PART));

/** The steps that keep { of, until, counts, rows }. The first holds no rows, so that all of them can be looked through quickly. */
export function keepSteps(ctx, { of, until, counts, rows }) {
  const Key = ctx.id();
  const step = (data) => ({ op: 'create', contentType: TYPE, id: ctx.id(), data: { Of: of, Until: until, Key, ...data } });
  const parts = partsOf(rows);
  return [step({ Part: 0, Parts: parts.length, Counts: counts }), ...parts.map((Rows, index) => step({ Part: index + 1, Rows }))];
}

export const mayKeep = (store) => Boolean(store.definition(TYPE)) && store.can('create', TYPE) && store.can('read', TYPE);
const mayUse = (store) => Boolean(store.definition(TYPE)) && store.can('read', TYPE);

/** Keeps a balance by itself. A server without the type, or no connection, is no fault: false then, and the next reader reads more. */
export async function keep(store, ctx, balance) {
  if (!mayKeep(store)) return false;
  try {
    await (store.batchNow ?? store.batch).call(store, keepSteps(ctx, balance), { key: ctx.id() });
    return true;
  } catch {
    return false;
  }
}

/**
 * What `read(counts)` gives when `count` finds the same before it and after it. People go on working while something is added up, and what comes in between
 * two reads may be in one of them only. So it is read again then, and null is given when that happened every time.
 */
export async function undisturbed(count, read) {
  let before = await count();
  for (let left = TRIES; left > 0; left -= 1) {
    const found = await read(before);
    const after = await count();
    if (deepEqual(before, after)) return found;
    before = after;
  }
  return null;
}

/**
 * Keeps the sum at the end of a day, unless that is done. `read` gives its rows, and `watch` counts whatever they are made from. True when it was kept now,
 * and false as well when somebody entered something at every try: it is kept the next time then.
 */
export async function keepSum(store, ctx, { of, until, countsNow, watch = () => countsNow(until), read }) {
  if ((await keptNear(store, of, until, countsNow))?.until === until) return false;
  const sum = await undisturbed(watch, async () => {
    const counts = await countsNow(until);
    return { counts, rows: Object.values(counts).every((count) => count === 0) ? [] : await read() };
  });
  if (!sum || Object.values(sum.counts).every((count) => count === 0)) return false;
  return keep(store, ctx, { of, until, ...sum });
}

/** Keys of balances that turned out to be wrong. This page does not use them again, also where a right one could not be kept in their place. */
const foundWrong = new Set();

/** Puts a balance that was counted in full in the place of one that is wrong. Of two for the same day the later one is used. */
export function keepInstead(store, ctx, wrong, balance) {
  foundWrong.add(wrong.key);
  return keep(store, ctx, balance);
}

/** The last days for which a balance is kept, newest first. They were not looked at any closer. */
export async function keptDays(store, of) {
  return [...new Set((await headsOf(store, of)).map(({ data }) => data.Until))].sort().reverse();
}

async function headsOf(store, of) {
  if (!mayUse(store)) return [];
  try {
    return await store.list(TYPE, { where: { Of: of, Part: 0 } });
  } catch (error) {
    // Without a connection, or with more than can be looked through, there is simply none.
    if (error.offline || error.cutOff) return [];
    throw error;
  }
}

/**
 * The kept balance nearest to `date`, before it or after it, that was made from what `countsNow(until)` counts today: { until, counts, rows, key } or null.
 * With { before: true } only one of that day or earlier.
 */
export async function keptNear(store, of, date, countsNow, { before = false } = {}) {
  const heads = (await headsOf(store, of)).filter(({ data }) => (!before || data.Until <= date) && !foundWrong.has(data.Key));
  const far = ({ data }) => Math.abs(Date.parse(data.Until) - Date.parse(date));
  const counted = new Map();
  for (const { data } of heads.sort((a, b) => far(a) - far(b))) {
    if (!counted.has(data.Until)) counted.set(data.Until, await countsNow(data.Until));
    if (!deepEqual(data.Counts, counted.get(data.Until))) continue;
    const rows = await rowsOf(store, data);
    if (rows) return { until: data.Until, counts: data.Counts, rows, key: data.Key };
  }
  return null;
}

/**
 * What `read(kept)` makes of the balance kept nearest to `date`, or of null when there is none. An entry or a void that comes into the kept days meanwhile
 * might be in neither part or taken off twice. So it is read again then, and at last without the balance.
 */
export async function fromNearest(store, of, date, countsNow, read, options) {
  for (let left = TRIES; left > 0; left -= 1) {
    const kept = await keptNear(store, of, date, countsNow, options);
    if (!kept) break;
    const found = await read(kept);
    if (deepEqual(kept.counts, await countsNow(kept.until))) return found;
  }
  return read(null);
}

async function rowsOf(store, { Key, Parts }) {
  if (Parts === 0) return [];
  const parts = (await store.list(TYPE, { where: { Key } })).filter((entry) => entry.data.Part > 0);
  return parts.length === Parts ? parts.sort((a, b) => a.data.Part - b.data.Part).flatMap((entry) => entry.data.Rows) : null;
}

/**
 * Sums kept in pieces, each from the end of the one before it: its counts are { after, entries }, and `after` is null in the first. countIn({ after, until })
 * counts the entries of such a piece today. Gives how far the pieces still fit, { until, rows }, and null for `until` when there are none.
 */
export async function keptPieces(store, of, countIn, { rows: withRows = true } = {}) {
  const heads = (await headsOf(store, of)).map((entry) => entry.data).sort((a, b) => (a.Until < b.Until ? 1 : -1));
  const chain = [];
  const longest = (after) => heads.find((data) => data.Counts.after === after && !(data.Until <= after));
  for (let next = longest(null); next; next = longest(next.Until)) chain.push(next);
  if (chain.length > 0 && await countIn({ after: null, until: chain.at(-1).Until }) !== chain.reduce((sum, data) => sum + data.Counts.entries, 0)) await cutWhereItEnds(chain, heads, countIn);
  if (!withRows) return { until: chain.at(-1)?.Until ?? null, rows: [] };
  const rows = [];
  for (const [index, data] of chain.entries()) {
    const more = await rowsOf(store, data);
    if (!more) return { until: chain[index - 1]?.Until ?? null, rows };
    rows.push(...more);
  }
  return { until: chain.at(-1)?.Until ?? null, rows };
}

/** Something was added in one of the pieces. Those before it are still right, and one kept again later may take its place. */
async function cutWhereItEnds(chain, heads, countIn) {
  chain.length = 0;
  for (let after = null; ;) {
    let fits = null;
    for (const data of heads.filter((one) => one.Counts.after === after && !(one.Until <= after))) {
      if (await countIn({ after, until: data.Until }) === data.Counts.entries) { fits = data; break; }
    }
    if (!fits) return;
    chain.push(fits);
    after = fits.Until;
  }
}
