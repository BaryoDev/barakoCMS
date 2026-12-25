import { Refused, newId, post } from './api.js';
import { panel } from './editor.js';
import { form } from './form.js';
import { count } from './words.js';

// A score or mark that was taken back stays on record with its value, and counts as empty.
export const standing = rows => rows.filter(r => !r.cleared);

/*
 * Asks why the emptied cells are taken back, and takes them back one by one. Each cell is { name, text, was }.
 * `load` reads the entries again first, and `nameOf` and `valueOf` say which cell an entry is and what it
 * holds, so a value that somebody else saved meanwhile is told and not taken back.
 */
export function askWhy({ path, one, cells, load, nameOf, valueOf, after, cancel }) {
  const names = cells.slice(0, 6).map(c => c.text).join('; ');
  return panel(`Take back ${count(cells.length, one)}?`, form({
    fields: [{ name: 'reason', label: 'Why', type: 'long', max: 500, required: true, hint: 'Such as: typed for the wrong learner. It is kept with what was there before.' }],
    action: `Take back ${count(cells.length, one)}`, cancel,
    async save({ reason }) {
      const there = new Map(standing(await load()).map(row => [nameOf(row), row]));
      const taken = [];
      const problems = new Map();
      for (const cell of cells) {
        const problem = await takeBack(path, there.get(cell.name), cell.was, valueOf, reason.trim());
        if (problem) problems.set(cell.name, problem); else taken.push(cell.name);
      }
      return () => after(taken, problems);
    },
  }), cells.length > 6 ? `${names}, and ${cells.length - 6} more.` : `${names}.`);
}

// In the middle, since the bar with the Save button stands over the bottom of the page.
export function showWhy(node) {
  node.querySelector('textarea').focus({ preventScroll: true });
  node.scrollIntoView({ block: 'center' });
}

async function takeBack(path, row, was, valueOf, reason) {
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
