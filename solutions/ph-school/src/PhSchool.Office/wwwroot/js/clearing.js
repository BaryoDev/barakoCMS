import { Refused, newId, post } from './api.js';
import { panel } from './editor.js';
import { form } from './form.js';
import { all, forget } from './records.js';
import { count } from './words.js';

// A score or mark that was taken back stays on record with its value, and counts as empty.
export const standing = rows => rows.filter(r => !r.Cleared);

/*
 * Asks why the emptied cells are taken back, and takes them back one by one. Each cell is
 * { name, text, was, where, valueOf }: `where` finds its entry, which is read again first, so a value that
 * somebody else saved meanwhile is told and not taken back.
 */
export function askWhy({ type, path, one, cells, after, cancel }) {
  const names = cells.slice(0, 6).map(c => c.text).join('; ');
  return panel(`Take back ${count(cells.length, one)}?`, form({
    fields: [{ name: 'reason', label: 'Why', type: 'long', max: 500, required: true, hint: 'Such as: typed for the wrong learner. It is kept with what was there before.' }],
    action: `Take back ${count(cells.length, one)}`, cancel,
    async save({ reason }) {
      const taken = [];
      const problems = new Map();
      for (const cell of cells) {
        const problem = await takeBack(type, path, cell, reason.trim());
        if (problem) problems.set(cell.name, problem); else taken.push(cell.name);
      }
      forget(type);
      return () => after(taken, problems);
    },
  }), cells.length > 6 ? `${names}, and ${cells.length - 6} more.` : `${names}.`);
}

async function takeBack(type, path, { was, where, valueOf }, reason) {
  const row = standing(await all(type, where))[0];
  if (!row) return null;
  if (valueOf(row) !== was) return { text: `Somebody else saved ${valueOf(row)} here. Look, then save again to take it back.`, was: valueOf(row) };
  try {
    await post(`/api/schools/${path}/${row.id}/clear`, { reason }, newId());
    return null;
  } catch (problem) {
    if (!(problem instanceof Refused) || problem.status === 0 || problem.status >= 500) throw problem;
    return problem.answer?.errors?.some(e => e.reason.includes('already cleared')) ? null : { text: problem.reasons.map(r => r.text).join(' ') };
  }
}
