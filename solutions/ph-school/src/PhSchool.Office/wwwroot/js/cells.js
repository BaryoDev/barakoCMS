import { Refused, newId, post } from './api.js';
import { change, createStep, forget, open } from './records.js';

const PER_BATCH = 100;

/*
 * Saves many small entries of one type, such as the marks of a day. `changes` is a Map from a cell's name
 * to { was, now, data }. The sheet is read again first, so pressing Save after a lost answer adds nothing
 * twice, and a cell somebody else changed is reported and not written over.
 */
export async function saveCells({ type, load, nameOf, valueOf, say = valueOf, changes }) {
  const there = new Map((await load()).map(row => [nameOf(row), row]));
  const uncleared = ({ Cleared, ClearReason, ClearedBy, ClearedAt, ...rest }) => rest;
  const saved = new Map();
  const problems = new Map();
  const added = [];
  const edited = [];
  for (const [name, cell] of changes) {
    const row = there.get(name);
    const value = row ? valueOf(row) : '';
    if (value === cell.now) saved.set(name, value);
    else if (value !== cell.was) problems.set(name, { text: `Somebody else saved ${row ? say(row) : 'nothing'} here. Look, then save again to replace it.`, was: value });
    else if (row) edited.push([name, cell, row]);
    else added.push([name, cell]);
  }
  const fail = (name, problem) => {
    if (!(problem instanceof Refused)) throw problem;
    problems.set(name, { text: problem.reasons.map(r => r.text).join(' ') });
  };
  const addOne = async ([name, cell]) => {
    try { await post('/api/contents', { contentType: type, data: cell.data }, newId()); saved.set(name, cell.now); } catch (problem) { fail(name, problem); }
  };
  for (let i = 0; i < added.length; i += PER_BATCH) {
    const part = added.slice(i, i + PER_BATCH);
    try {
      await post('/api/contents/batch', { steps: part.map(([, cell]) => createStep(type, cell.data)) }, newId());
      for (const [name, cell] of part) saved.set(name, cell.now);
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      // A batch is all or nothing. One by one, only the cell that is wrong stays unsaved.
      if (problem.status === 400 || problem.status === 409) for (const one of part) await addOne(one);
      else for (const [name] of part) fail(name, problem);
    }
  }
  for (const [name, cell, row] of edited) {
    try {
      const now = await open(row.id);
      await change(type, row.id, { ...uncleared(now.data), ...cell.data }, now.tag, newId());
      saved.set(name, cell.now);
    } catch (problem) { fail(name, problem); }
  }
  forget(type);
  return { saved, problems };
}
