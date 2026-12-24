// A long quotation is copied into its new version in several steps. The draft itself says what it is a copy of, so anyone can go on with it on any device.
import { fail } from './common.mjs';

// Every item is checked and priced again by the server, so a step stays small enough to be answered in time by a slow one.
export const AT_ONCE = 40;

const NOTE = /^Copy of ([0-9a-f-]{36}): (\d+) work items(, at the unit costs of today)?\.$/i;
export const copyNote = ({ source, count, refresh }) => `Copy of ${source}: ${count} work items${refresh ? ', at the unit costs of today' : ''}.`;

/** { source, count, refresh } of a draft made in several steps, null for every other estimate. */
export function copyNoteOf(data) {
  const [, source, count, refresh] = NOTE.exec(data.EndReason ?? '') ?? [];
  return source ? { source, count: Number(count), refresh: Boolean(refresh) } : null;
}

/** The place of an item makes its id, so the same item cannot be put in twice. */
export const copyId = (estimate, sort) => `${estimate.slice(0, 24)}${sort.toString(16).padStart(12, '0')}`;

/** { done, count } while work items are still missing, null once they were all put in. An item removed later was still put in. */
export async function copyLeft(store, { id, data }) {
  const note = copyNoteOf(data);
  if (!note) return null;
  const held = new Set((await store.list('estimateItem', { where: { Estimate: id } })).map((item) => item.data.Sort).filter((sort) => sort <= note.count));
  return held.size < note.count ? { done: held.size, count: note.count } : null;
}

export async function needWhole(store, estimate) {
  const left = await copyLeft(store, estimate);
  if (left) fail(`Only ${left.done} of the ${left.count} work items are in this quotation. Put in the rest first.`, 'estimate');
}
