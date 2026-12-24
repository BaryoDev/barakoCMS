import { Refused, newId } from './api.js';

const SAVED = 'The server has it already, from the first time you pressed. Close this form and look at what is there before you add another one.';
const refusedKey = p => p.answer == null && [409, 422].includes(p.status);

/*
 * A save that can be pressed again. The server knows it again by its key, and the key stays the same until
 * a save has worked. When an answer is lost nobody knows whether it was saved. The next press then finds out:
 * with the same values the server gives its first answer, or saves now if the first never arrived. With other
 * values it refuses the key once the first was saved, and then the first is asked for as it was.
 * `late` in the answer says that the values given now were not the ones that were saved.
 */
export function once(send) {
  let key = newId();
  let lost = [];

  async function firstOf(problem) {
    if (problem.text.includes('in progress')) throw new Refused(409, [{ text: 'The server is still busy with the first time you pressed. Wait a few seconds and press again.' }]);
    for (const values of lost) {
      try { return await send(values, key); } catch (again) {
        if (!(again instanceof Refused) || !refusedKey(again)) throw again;
      }
    }
    throw new Refused(409, [{ text: SAVED }]);
  }

  async function save(values) {
    let answer;
    let late = false;
    try {
      answer = await send(values, key);
    } catch (problem) {
      if (!(problem instanceof Refused)) throw problem;
      if (problem.status === 0 || problem.status >= 500) lost.push(values);
      if (!lost.length || !refusedKey(problem)) throw problem;
      answer = await firstOf(problem);
      late = true;
    }
    if (answer !== 'stay') { key = newId(); lost = []; }
    return { answer, late };
  }

  save.unsure = () => lost.length > 0;
  return save;
}
