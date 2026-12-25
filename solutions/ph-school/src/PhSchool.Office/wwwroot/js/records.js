import { Refused, ask, call, get, json, newId, post, put } from './api.js';
import { grade, ownNames, shortDate, today } from './words.js';

const PAGE = 100;
const MINUTE = 60_000;

// What a school sets up before the year starts and seldom touches after that.
const SET_UP = ['school-year', 'school-term', 'section', 'subject', 'class', 'document-requirement', 'voucher-programme', 'programme-term', 'slot-allotment', 'fee-schedule-line', 'payment-plan', 'payment-plan-date', 'school-profile'];
let known = new Map();

const placeOf = learner => ({ Learner: learner });
const nameOfList = (type, where) => `${type}?${JSON.stringify(where)}`;
const forgetIf = gone => { for (const name of [...known.keys()]) if (gone(name)) known.delete(name); };

export const forget = (...types) => forgetIf(name => types.includes(name.split('?')[0]));
export const forgetEverything = () => { known = new Map(); calledHere.clear(); };

const query = (type, where) => Object.entries(where)
  .reduce((text, [field, value]) => `${text}&filter[${field}][eq]=${encodeURIComponent(value)}`, `contentType=${type}`);

const flat = item => ({ ...item.data, id: item.id, state: item.lifecycleState, savedBy: item.lastModifiedByName });
const pageOf = (type, where, page) => get(`/api/contents?${query(type, where)}&pageSize=${PAGE}&sortOrder=asc&page=${page}`);

// Every entry of a type, page by page. `where` holds ids, codes and dates only, never a child's details.
export async function all(type, where = {}) {
  const first = await pageOf(type, where, 1);
  const rest = await inTurns(Array.from({ length: Math.ceil(first.totalItems / PAGE) - 1 }, (_, i) => i + 2), page => pageOf(type, where, page));
  return [first, ...rest].flatMap(p => p.items.map(flat));
}

async function inTurns(items, run, atOnce = 6) {
  const answers = [];
  for (let i = 0; i < items.length; i += atOnce) answers.push(...await Promise.all(items.slice(i, i + atOnce).map(run)));
  return answers;
}

export function keepFor(name, time, ask) {
  const now = known.get(name);
  if (now && Date.now() - now.at < time) return now.answer;
  const answer = ask().catch(problem => { known.delete(name); throw problem; });
  known.set(name, { at: Date.now(), answer });
  return answer;
}

/*
 * The same, kept in memory for a short while, so the screens share it, or until something of that type is
 * saved here. Not longer, since a colleague at another computer changes the same records. Pressing the tab
 * of the open screen reads everything again.
 */
export const kept = (type, where = {}) => keepFor(nameOfList(type, where), SET_UP.includes(type) ? 5 * MINUTE : MINUTE, () => all(type, where));

// Every row of an answer that comes in pages.
async function pages(path) {
  const part = page => get(`${path}${path.includes('?') ? '&' : '?'}pageSize=${PAGE}&page=${page}`);
  const first = await part(1);
  const rest = await inTurns(Array.from({ length: Math.max(0, Math.ceil(first.totalItems / PAGE) - 1) }, (_, i) => i + 2), part);
  return [first, ...rest].flatMap(answer => answer.items);
}

// Two children can have the same name. The birth date tells them apart, or for a role that may not see it, the section.
export async function toldApart(rows, seesDates) {
  const plain = ownNames(rows, r => r.name);
  const alike = seesDates ? rows.filter(r => plain.get(r.id) !== r.name) : [];
  const born = new Map(await inTurns(alike, async r => [r.id, (await learner(r.learner ?? r.id))?.BirthDate]));
  return ownNames(rows, r => r.name, [r => born.get(r.id) && `born ${shortDate(born.get(r.id))}`, r => r.place]);
}

// What the learners with these ids are called, as a function of the id.
export async function namesOf(ids, seesDates) {
  const own = [...new Set(ids)];
  const parts = Array.from({ length: Math.ceil(own.length / PAGE) }, (_, i) => own.slice(i * PAGE, (i + 1) * PAGE));
  const answers = await inTurns(parts, part => get(`/api/schools/learners/names?${part.map(id => `ids=${id}`).join('&')}`));
  const names = await toldApart(answers.flat().map(l => ({ id: l.id, name: l.displayName })), seesDates);
  return id => names.get(id) ?? 'A learner who is not on the list';
}

// Everybody of a school year, or who has one status in it, by name.
export const everybody = (year, status) => {
  const path = `/api/schools/enrolments?schoolYear=${year.StartYear}${status ? `&status=${status}` : ''}`;
  return keepFor(path, MINUTE, () => pages(path));
};

const members = path => keepFor(path, MINUTE, async () => {
  const rows = await pages(path);
  const names = ownNames(rows.map(l => ({ id: l.learnerId, name: l.displayName })), l => l.name);
  return rows.map(l => ({ ...l, displayName: names.get(l.learnerId) }));
});
// What was entered in a class for one term. A list the role may not read is null, and shown as empty.
export async function classRecords(cls, term) {
  const answer = await get(`/api/schools/classes/${cls}/records?termId=${term}`);
  return Object.fromEntries(['items', 'scores', 'excuses', 'ratings', 'yearEndRatings'].map(list => [list, answer[list] ?? []]));
}
export const sectionMarks = async (section, day) => (await get(`/api/schools/sections/${section}/attendance?from=${day}&to=${day}`)).marks;
export const classList = id => members(`/api/schools/classes/${id}/learners`);
export const sectionList = id => members(`/api/schools/sections/${id}/learners`);

/*
 * The learners a name or LRN fits, found by the server, with their place in the year. It goes in the body:
 * a name in an address would end up in logs and in the browser's history.
 */
export async function find(text, year, { page = 1, size = 50 } = {}) {
  const answer = await ask('/api/schools/learners/search', { text, schoolYear: year?.StartYear ?? Number(today().slice(0, 4)), page, pageSize: size });
  const rows = answer.items.map(l => ({ ...l, id: l.learnerId }));
  const names = ownNames(rows, l => l.displayName, [l => l.birthDate && `born ${shortDate(l.birthDate)}`, l => l.lrn && `LRN ends in ${l.lrn.slice(-4)}`, l => l.gradeLevel != null && placeName(l)]);
  for (const l of rows) { l.name = names.get(l.id); calledHere.set(l.id, l.name); }
  return { rows, total: answer.totalItems };
}

// The choices of a box where a learner is typed, or with `pick` the enrolment of the learner in the year.
export const byTyping = (office, pick = l => l.id) => async text =>
  (await find(text, office.year, { size: 20 })).rows.filter(pick).map(l => [pick(l), l.lrn && !l.name.includes('LRN') ? `${l.name} (LRN ends in ${l.lrn.slice(-4)})` : l.name]);

export const placeName = l => l.section ? `${grade(l.gradeLevel)} ${l.section}` : grade(l.gradeLevel);

// What a learner was called where a person chose them, which can be more than the name when two have the same.
const calledHere = new Map();

export const learner = id => keepFor(`learner:${id}`, MINUTE, async () => {
  try {
    const { data } = await open(id);
    return { ...data, id };
  } catch (problem) {
    if (problem instanceof Refused && problem.status === 404) return null;
    throw problem;
  }
});

export async function calledOf(id, year) {
  const it = await learner(id);
  if (!calledHere.has(id)) await find(`${it.LastName} ${it.FirstName}`, year);
  return calledHere.get(id) ?? plainName(it);
}

// The places of one learner in a year, always as they are now.
export const enrolmentsOf = async (learner, year) =>
  (await keepFor(nameOfList('enrolment', placeOf(learner)), 5_000, () => all('enrolment', placeOf(learner)))).filter(e => e.SchoolYear === year);

// Also out of the lists of a section, which the learner may have joined or left.
export const forgetPlace = learner => forgetIf(name => name === nameOfList('enrolment', placeOf(learner)) || name.startsWith('/api/schools/'));

function changedHere(type, id, data) {
  if (type === 'enrolment') { forgetPlace(data.Learner); return; }
  forget(type);
  if (type === 'learner') { forgetIf(name => name === `learner:${id}` || name.startsWith('/api/schools/')); calledHere.clear(); }
}

export const shape = type => keepFor(`shape:${type}`, 15 * MINUTE, () => get(`/api/contents/types/${type}`));

// Who works at the school, or null for a role that may not see the list.
export const staff = () => keepFor('staff', 5 * MINUTE, async () => {
  try {
    return await pages('/api/schools/staff');
  } catch (problem) {
    if (problem instanceof Refused && problem.status === 403) return null;
    throw problem;
  }
});

// Somebody by id, also who has left, or null.
export const staffMember = id => keepFor(`staff:${id}`, 5 * MINUTE, async () => (await get(`/api/schools/staff?ids=${id}`)).items[0] ?? null);

const middleInitial = name => { const letter = /\p{L}/u.exec(name ?? '')?.[0]; return letter && `${letter.toUpperCase()}.`; };
const plainName = l => `${l.LastName}, ${[l.FirstName, l.NameExtension, middleInitial(l.MiddleName)].filter(Boolean).join(' ')}`;
export async function open(id) {
  const response = await call('GET', `/api/contents/${id}`);
  const item = await json(response);
  return { data: item.data, tag: response.headers.get('ETag'), state: item.lifecycleState };
}

export async function create(type, data, key) {
  const made = await post('/api/contents', { contentType: type, data }, key);
  changedHere(type, null, data);
  return made.id;
}

// Sends the whole entry back with the version it was read at, so a newer change by somebody else is not lost.
export async function change(type, id, data, tag, key) {
  await put(`/api/contents/${id}`, { data }, key, tag && { 'If-Match': tag });
  changedHere(type, id, data);
}

export const createStep = (type, data) => ({ op: 'create', id: newId(), contentType: type, data });
