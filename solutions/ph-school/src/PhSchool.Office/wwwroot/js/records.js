import { Refused, ask, call, get, json, newId, post, put } from './api.js';
import { byName, grade, ownNames, recordCode, sectionName, shortDate, today } from './words.js';

const PAGE = 100;
const MINUTE = 60_000;

// What a school sets up before the year starts and seldom touches after that.
const SET_UP = ['school-year', 'school-term', 'section', 'subject', 'class', 'document-requirement', 'voucher-programme', 'programme-term', 'slot-allotment', 'fee-schedule-line', 'payment-plan', 'payment-plan-date', 'school-profile'];
// The long lists, and how long one is used before all of it is read again.
const WHOLE_FOR = { learner: 15 * MINUTE, enrolment: 2 * MINUTE };
const growsWithSchool = (type, where) => type in WHOLE_FOR && Object.keys(where).every(field => field === 'SchoolYear');
let known = new Map();
let lists = new Map();

const placeOf = learner => ({ Learner: learner });
const nameOfList = (type, where) => `${type}?${JSON.stringify(where)}`;
const forgetIf = gone => { for (const name of [...known.keys()]) if (gone(name)) known.delete(name); };

export function forget(...types) {
  forgetIf(name => types.includes(name.split('?')[0]));
  for (const list of [...lists.values()]) if (types.includes(list.type)) list.whole = list.read = 0;
}
export const forgetEverything = () => { known = new Map(); lists = new Map(); calledHere.clear(); };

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
export const kept = (type, where = {}) => growsWithSchool(type, where) ? grown(listOf(type, where), WHOLE_FOR[type]) : keepFor(nameOfList(type, where), SET_UP.includes(type) ? 5 * MINUTE : MINUTE, () => all(type, where));

/*
 * The lists that grow with the school take a request for every hundred entries. The server lists the oldest
 * first, so what was added since is on the last page: that one is read again each time, and the whole list
 * only once in a while, for what a colleague changed in an older entry.
 */
const listOf = (type, where) => {
  const name = nameOfList(type, where);
  if (!lists.has(name)) lists.set(name, { type, where, rows: null, read: 0, whole: 0 });
  return lists.get(name);
};

function grown(list, wholeFor) {
  if (list.rows && Date.now() - list.read < 10_000) return Promise.resolve(list.rows);
  return list.reading ??= readList(list, wholeFor).finally(() => { list.reading = null; });
}

async function readList(list, wholeFor) {
  const now = Date.now();
  const longer = list.rows && now - list.whole < wholeFor ? await readEnd(list) : null;
  if (!longer) {
    list.rows = await all(list.type, list.where);
    list.whole = now;
  } else list.rows = longer;
  list.read = now;
  return list.rows;
}

// Null when the end does not fit the rest, because an entry is gone or many were added. Then all is read again.
async function readEnd({ type, where, rows }) {
  const from = Math.floor(rows.length / PAGE) * PAGE;
  const answer = await pageOf(type, where, from / PAGE + 1);
  const end = answer.items.map(flat);
  const before = new Set(rows.slice(0, from).map(r => r.id));
  const fits = from + end.length === answer.totalItems && !end.some(r => before.has(r.id)) && rows.slice(from).every(r => end.some(e => e.id === r.id));
  return fits ? [...rows.slice(0, from), ...end] : null;
}

// In their own places, since the end of the list is found by where it begins.
function putIn(list, fresh) {
  if (!list?.rows) return;
  const byId = new Map(fresh.map(r => [r.id, r]));
  const here = new Set(list.rows.map(r => r.id));
  list.rows = [...list.rows.map(r => byId.get(r.id) ?? r), ...fresh.filter(r => !here.has(r.id))];
}

export async function learners() {
  const list = listOf('learner', {});
  const rows = await kept('learner');
  if (list.namedOf !== rows) {
    const names = await namesOf(rows);
    list.named = rows.map(l => ({ ...l, shown: names.get(l.id) }));
    list.byId = new Map(list.named.map(l => [l.id, l]));
    list.namedOf = rows;
  }
  return { list: list.named, byId: list.byId };
}

// Two children can have the same name. The birth date tells them apart, or for a role that may not see it, the section.
async function namesOf(rows) {
  const hints = [l => l.BirthDate && `born ${shortDate(l.BirthDate)}`, l => l.Lrn && `LRN ends in ${l.Lrn.slice(-4)}`];
  const names = ownNames(rows, plainName, hints);
  if (!yearInUse || !rows.some(l => names.get(l.id).includes(recordCode(l.id)))) return names;
  try {
    const [places, sections] = await Promise.all(['enrolment', 'section'].map(type => kept(type, { SchoolYear: yearInUse })));
    const sectionOf = new Map(places.filter(e => e.state !== 'Cancelled').map(e => [e.Learner, e.Section ? sectionName(sections.find(s => s.id === e.Section)) : grade(e.GradeLevel)]));
    return ownNames(rows, plainName, [...hints, l => sectionOf.get(l.id)]);
  } catch (problem) {
    if (problem instanceof Refused && problem.status === 403) return names;
    throw problem;
  }
}

let yearInUse = null;
export const useYear = id => { yearInUse = id; };

// Every row of an answer that comes in pages.
async function pages(path) {
  const rows = [];
  for (let page = 1; ; page++) {
    const answer = await get(`${path}?pageSize=${PAGE}&page=${page}`);
    rows.push(...answer.items);
    if (rows.length >= answer.totalItems || !answer.items.length) return rows;
  }
}

const members = path => keepFor(path, MINUTE, async () => {
  const rows = await pages(path);
  const names = ownNames(rows.map(l => ({ id: l.learnerId, name: l.displayName })), l => l.name);
  return rows.map(l => ({ ...l, displayName: names.get(l.learnerId) }));
});
export const classList = id => members(`/api/schools/classes/${id}/learners`);
export const sectionList = id => members(`/api/schools/sections/${id}/learners`);

/*
 * The learners a name or LRN fits, found by the server, with their place in the year. It goes in the body:
 * a name in an address would end up in logs and in the browser's history.
 */
export async function find(text, year, { page = 1, size = 50, seesDates } = {}) {
  const answer = await ask('/api/schools/learners/search', { text, schoolYear: year?.StartYear ?? Number(today().slice(0, 4)), page, pageSize: size });
  const rows = answer.items.map(l => ({ ...l, id: l.learnerId }));
  const several = ownNames(rows, l => l.displayName);
  const born = new Map(seesDates ? await inTurns(rows.filter(l => several.get(l.id) !== l.displayName), async l => [l.id, (await learner(l.id))?.BirthDate]) : []);
  const names = ownNames(rows, l => l.displayName, [l => born.get(l.id) && `born ${shortDate(born.get(l.id))}`, l => l.lrn && `LRN ends in ${l.lrn.slice(-4)}`, l => l.gradeLevel != null && placeName(l)]);
  for (const l of rows) { l.name = names.get(l.id); calledHere.set(l.id, l.name); }
  return { rows, total: answer.totalItems };
}

// The choices of a box where a learner is typed, or with `pick` the enrolment of the learner in the year.
export const byTyping = (office, pick = l => l.id) => async text =>
  (await find(text, office.year, { size: 20, seesDates: office.me.reads('learner') })).rows.filter(pick).map(l => [pick(l), l.lrn && !l.name.includes('LRN') ? `${l.name} (LRN ends in ${l.lrn.slice(-4)})` : l.name]);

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

export async function calledOf(id, year, seesDates) {
  const it = await learner(id);
  if (!calledHere.has(id)) await find(`${it.LastName} ${it.FirstName}`, year, { seesDates });
  return calledHere.get(id) ?? nameOf(it);
}

// The places of one learner in a year, always as they are now, and the list of the year with them.
export async function enrolmentsOf(learner, year) {
  const rows = (await keepFor(nameOfList('enrolment', placeOf(learner)), 5_000, () => all('enrolment', placeOf(learner)))).filter(e => e.SchoolYear === year);
  putIn(lists.get(nameOfList('enrolment', { SchoolYear: year })), rows);
  return rows;
}

// Also out of the lists of a section, which the learner may have joined or left.
export const forgetPlace = learner => forgetIf(name => name === nameOfList('enrolment', placeOf(learner)) || name.startsWith('/api/schools/'));

// After a save here. A long list is not thrown away for one entry.
function changedHere(type, id, data) {
  if (type === 'enrolment') { forgetPlace(data.Learner); return; }
  if (type !== 'learner') { forget(type); return; }
  if (id) { forgetIf(name => name === `learner:${id}`); calledHere.clear(); }
  const list = listOf('learner', {});
  if (id) putIn(list, [{ ...data, id }]); else list.read = 0;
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
export const nameOf = l => l ? l.shown ?? plainName(l) : 'A learner who is not on the list';

export const sortByLearner = (rows, learnerOf) => rows.sort((a, b) => byName(nameOf(learnerOf(a)), nameOf(learnerOf(b))));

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
