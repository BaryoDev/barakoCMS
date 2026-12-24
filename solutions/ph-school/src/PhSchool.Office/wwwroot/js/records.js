import { Refused, call, get, newId, put } from './api.js';
import { byName } from './words.js';

const PAGE = 100;
let known = new Map();

export const forget = (...types) => { for (const name of [...known.keys()]) if (types.includes(name.split('?')[0])) known.delete(name); };
export const forgetEverything = () => { known = new Map(); };

const query = (type, where) => Object.entries(where)
  .reduce((text, [field, value]) => `${text}&filter[${field}][eq]=${encodeURIComponent(value)}`, `contentType=${type}`);

const flat = item => ({ ...item.data, id: item.id, state: item.lifecycleState, savedBy: item.lastModifiedByName });

// Every entry of a type, page by page. `where` holds ids, codes and dates only, never a child's details.
export async function all(type, where = {}) {
  const path = `/api/contents?${query(type, where)}&pageSize=${PAGE}&sortOrder=asc`;
  const first = await get(`${path}&page=1`);
  const rest = await inTurns(Array.from({ length: Math.ceil(first.totalItems / PAGE) - 1 }, (_, i) => i + 2), page => get(`${path}&page=${page}`));
  return [first, ...rest].flatMap(p => p.items.map(flat));
}

async function inTurns(items, run, atOnce = 6) {
  const answers = [];
  for (let i = 0; i < items.length; i += atOnce) answers.push(...await Promise.all(items.slice(i, i + atOnce).map(run)));
  return answers;
}

const FRESH_FOR = 60_000;

function keepFor(name, ask) {
  const now = known.get(name);
  if (now && Date.now() - now.at < FRESH_FOR) return now.answer;
  const answer = ask().catch(problem => { known.delete(name); throw problem; });
  known.set(name, { at: Date.now(), answer });
  return answer;
}

// The same, kept in memory for a minute, or until something of that type is saved here. Not longer,
// since a colleague at another computer changes the same records.
export const kept = (type, where = {}) => keepFor(`${type}?${JSON.stringify(where)}`, () => all(type, where));

export const shape = type => keepFor(`shape:${type}`, () => get(`/api/contents/types/${type}`));

// Who works at the school, or null while the server does not have that list.
export const staff = () => keepFor('staff', () => get('/api/schools/staff').then(answer => answer.items, problem => {
  if (problem instanceof Refused && problem.status === 404) return null;
  throw problem;
}));

const middleInitial = name => { const letter = /\p{L}/u.exec(name ?? '')?.[0]; return letter && `${letter.toUpperCase()}.`; };
export const nameOf = l => l ? `${l.LastName}, ${[l.FirstName, l.NameExtension, middleInitial(l.MiddleName)].filter(Boolean).join(' ')}` : 'A learner who is not on the list';

export async function learners() {
  const list = await kept('learner');
  return { list, byId: new Map(list.map(l => [l.id, l])) };
}

export const sortByLearner = (rows, learnerOf) => rows.sort((a, b) => byName(nameOf(learnerOf(a)), nameOf(learnerOf(b))));

export async function open(id) {
  const response = await call('GET', `/api/contents/${id}`);
  const item = await response.json();
  return { data: item.data, tag: response.headers.get('ETag'), state: item.lifecycleState };
}

export async function create(type, data, key) {
  const made = await call('POST', '/api/contents', { body: { contentType: type, data }, key }).then(r => r.json());
  forget(type);
  return made.id;
}

// Sends the whole entry back with the version it was read at, so a newer change by somebody else is not lost.
export async function change(type, id, data, tag, key) {
  await put(`/api/contents/${id}`, { data }, key, tag && { 'If-Match': tag });
  forget(type);
}

export const createStep = (type, data) => ({ op: 'create', id: newId(), contentType: type, data });

export async function createMany(type, steps) {
  for (let i = 0; i < steps.length; i += 100) {
    const part = steps.slice(i, i + 100);
    await call('POST', '/api/contents/batch', { body: { steps: part }, key: part[0].id });
  }
  forget(type);
}
