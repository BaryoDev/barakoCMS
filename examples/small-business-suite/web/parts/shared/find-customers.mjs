// Finding a customer among more than a page can hold. The device reads the newest, and when there are more the store looks for what is typed.
import { useEffect, useState } from '../../shell/kit.mjs';

/** So many of the newest are read to choose from. */
export const NEWEST = 5000;
const FIELDS = ['LastName', 'FirstName', 'Company', 'Phone', 'IdNumber', 'Address'];
const MOST = 1000;
const PAUSE = 300;

/** The customers who have the longest word typed in one of their fields, newest first. Those without the other words are among them. `capped` is true when there are more than were read. */
export async function findCustomers(store, text) {
  const word = String(text ?? '').trim().split(/[\s,]+/).sort((a, b) => b.length - a.length)[0];
  if (!word) return Object.assign([], { capped: false });
  const lists = await Promise.all(FIELDS.map((name) => store.list('customer', { where: { [name]: { contains: word } }, state: 'Active', limit: MOST })));
  const found = [...new Map(lists.flat().map((entry) => [entry.id, entry])).values()];
  return Object.assign(found, { capped: lists.some((list) => list.capped) });
}

/** What `find` gives for a text, asked when the typing pauses: { found, error, looking }. Without a `find` or a text `found` is null. It is asked again when `asOf` changes. */
export function useFound(find, text, asOf = null) {
  const [answer, setAnswer] = useState({ text: null, find: null, asOf: null, found: null });
  const wanted = Boolean(find && text.trim());
  useEffect(() => {
    if (!wanted) return undefined;
    let isOld = false;
    const answered = (more) => { if (!isOld) setAnswer({ text, find, asOf, found: null, ...more }); };
    const timer = setTimeout(() => find(text).then((found) => answered({ found }), (error) => answered({ error })), PAUSE);
    return () => { isOld = true; clearTimeout(timer); };
  }, [find, text, asOf, wanted]);
  const isAnswered = wanted && answer.text === text && answer.find === find;
  return { found: isAnswered ? answer.found : null, error: isAnswered ? answer.error : null, looking: wanted && !(isAnswered && answer.asOf === asOf) };
}
