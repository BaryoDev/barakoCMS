// The server's write path in the browser: the same checks in the same order, the same status codes.
//
//   const store = new LocalStore(packageDocument, { persistence, clock, user, selfTransitions, timeZone });
//
//   persistence       MemoryPersistence (the default) or IndexedDbPersistence
//   clock             () => Date
//   user              { id, name, roles: [name] }; the role SuperAdmin may do everything a type allows
//   selfTransitions   { type: [Transition] } a person may make on an entry they created (package/dist/self-transitions.json).
//                     Without it such a transition is refused with 403, as on a server without the setting.
//   timeZone          the zone $TODAY uses in a rule that names none
//   isCopy            this store holds a part of what a server has: numbered fields stay empty for the server to fill, and an entry that is
//                     named and is not here is not refused, since the server may well have it
//   listCap           how many entries a list holds that was asked for without a limit. This store has everything here, so there is none by itself
//
// An answer of batch is { steps: [{ index, op, id, state }] }. A refused batch changes nothing and throws StoreError.

import { Dec, dec } from './decimal.mjs';
import { evaluateRules, UnsupportedRule, wallClock } from './rules.mjs';
import { asJson, CutOff, keyOf, lower, NO_REASON, PackageView, plain, same, StoreError, valueOf } from './package.mjs';
import { validateEntry } from './validate.mjs';
import { conditionsOf, meets } from './filters.mjs';
import { MemoryPersistence } from './persistence.mjs';

export { StoreError } from './package.mjs';
export { MemoryPersistence, IndexedDbPersistence } from './persistence.mjs';

const MAX_STEPS = 100;
const KEY_KEPT_MS = 24 * 60 * 60 * 1000;
const EXPORT_VERSION = 1;
const FORBIDDEN = 'Forbidden.';
const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const EMPTY_ID = '00000000-0000-0000-0000-000000000000';
const STATUSES = ['draft', 'published', 'archived'];

export class LocalStore {
  #view;
  #persistence;
  #clock;
  #selfTransitions;
  #timeZone;
  #isCopy;
  #listCap;
  #listeners = new Set();
  #state = new State();
  #turn;

  constructor(packageDocument, { persistence = new MemoryPersistence(), clock = () => new Date(), user, selfTransitions = {}, timeZone = 'UTC', isCopy = false, listCap = Infinity } = {}) {
    this.#view = packageDocument instanceof PackageView ? packageDocument : new PackageView(packageDocument);
    this.#persistence = persistence;
    this.#clock = clock;
    this.#selfTransitions = new Set(Object.entries(selfTransitions).flatMap(([type, names]) => names.map((name) => lower(`${type}/${name}`))));
    this.#timeZone = timeZone;
    this.#isCopy = isCopy;
    this.#listCap = listCap;
    this.user = user;
    this.#follow(persistence.load().then((records) => this.#state.load(records)));
  }

  async batch(steps, { key } = {}) {
    const body = JSON.stringify({ steps });
    return this.#write(({ work, now }) => {
      const answered = key ? work.answerTo(this.user.id, key, body, now) : null;
      if (answered) return answered;
      const sent = JSON.parse(body).steps;
      checkShape(sent);
      const answer = { steps: new Batch(this.#context(work, now)).run(sent) };
      if (key) work.remember(this.user.id, key, body, answer, now);
      return answer;
    });
  }

  /** Sets the time this store goes by: () => Date. A sample business that fills in past days needs it. */
  set clock(clock) {
    this.#clock = clock;
  }

  get clock() {
    return this.#clock;
  }

  /** Replaces the data of an entry of a type kept up to date in place: a room, a price, a customer. */
  async update(id, data, { version } = {}) {
    const sent = asJson(data);
    return this.#write(({ work, now }) => new Batch(this.#context(work, now)).update(lower(id), sent, version));
  }

  /** Takes entries a server already holds as they are, unchecked, and drops the ones named in remove. */
  async adopt({ put = [], remove = [] }) {
    return this.#write(({ work }) => {
      for (const id of remove) work.remove(id);
      for (const entry of put) work.put(asJson(entry));
    });
  }

  /**
   * Newest first, or oldest first. With a `limit` the answer may be cut off, and says so in `capped`. Without one it never is: a list
   * that is too long is refused, so nobody can add up a part of it by mistake. `upTo` lets one list be longer than others.
   */
  async list(typeName, { where = {}, state, limit, oldest = false, upTo = 0 } = {}) {
    await this.#ready();
    const type = this.#knownType(typeName);
    const wanted = conditionsOf(type, where);
    const found = [];
    let total = 0;
    const most = limit ?? Math.max(this.#listCap, upTo);
    const entries = [...this.#state.newestFirst(type.name)];
    for (const entry of oldest ? entries.reverse() : entries) {
      if (state !== undefined && !same(entry.state, state)) continue;
      if (!meets(entry.data, wanted)) continue;
      if (!this.#view.allows(this.user, 'read', type.name, { entry })) continue;
      total++;
      if (found.length < most) found.push(this.#shown(entry));
    }
    return neverCut(withTotals(found, total), limit);
  }

  async get(id) {
    await this.#ready();
    const entry = this.#state.entry(lower(id));
    if (!entry) return null;
    if (!this.#view.allows(this.user, 'read', entry.type, { entry })) throw new StoreError(403, FORBIDDEN);
    return this.#shown(entry);
  }

  #shown(entry) {
    const shown = publicEntry(entry);
    for (const name of this.#view.withheld(this.user, this.#view.type(entry.type))) delete shown.data[name];
    return shown;
  }

  preview(typeName, data) {
    return plain(this.#view.compute(this.#knownType(typeName), asJson(data)));
  }

  definition(typeName) {
    return this.#view.type(typeName)?.definition;
  }

  can(action, typeName, transition) {
    if (action === 'update' && !this.#view.editable(typeName)) return false;
    return this.#view.type(typeName) !== undefined && this.#view.allows(this.user, action, typeName, { transition });
  }

  /** Calls fn({ ids, types }) after every change. Returns the function that stops it. */
  on(event, fn) {
    if (event !== 'change') throw new TypeError(`A store has no event '${event}'.`);
    this.#listeners.add(fn);
    return () => this.#listeners.delete(fn);
  }

  async exportAll() {
    await this.#ready();
    return structuredClone({ version: EXPORT_VERSION, package: { name: this.#view.name, version: this.#view.version }, records: this.#state.records() });
  }

  /** Replaces everything in this store with what exportAll gave. Nothing changes when the file does not fit. */
  async importAll(document) {
    if (document?.version !== EXPORT_VERSION || !Array.isArray(document.records)) throw new StoreError(400, 'This is not a file this program exported.');
    const unknown = document.records.find(([key, record]) => key.startsWith('entry:') && !this.#view.type(record.type));
    if (unknown) throw new StoreError(400, `This file holds a '${unknown[1].type}', which this program does not keep.`);
    await this.#replace(structuredClone(document.records));
  }

  async reset() {
    await this.#replace([]);
  }

  /** The turn that is running, so a caller sees every write it already asked for. */
  #ready() {
    return this.#turn;
  }

  /** One write at a time: each applies to memory, then to the database, and is undone if either refuses. */
  #write(apply) {
    const turn = this.#turn.then(async () => {
      const work = new Work(this.#state, this.#view);
      let answer;
      try {
        answer = apply({ work, now: this.#clock() });
        if (work.changed()) await this.#persist(work.records());
      } catch (error) {
        work.undo();
        throw error;
      }
      this.#tell(work.touched());
      return answer;
    });
    this.#follow(turn);
    return turn;
  }

  async #persist(records) {
    try {
      await this.#persistence.commit(records);
    } catch (cause) {
      throw new StoreError(500, `Nothing was saved, because this device refused to store it: ${cause?.message ?? cause}`, { cause });
    }
  }

  async #replace(records) {
    const turn = this.#turn.then(async () => {
      const state = new State();
      state.load(records);
      const before = await this.#persistence.load();
      const kept = new Set(records.map(([key]) => key));
      await this.#persistence.commit({ put: records, remove: before.map(([key]) => key).filter((key) => !kept.has(key)) });
      this.#state = state;
      this.#tell({ ids: [], types: this.#view.types().map((type) => type.name) });
    });
    this.#follow(turn);
    return turn;
  }

  /** A refused write must not stop the ones after it, and a store that never loaded must. */
  #follow(turn) {
    const before = this.#turn;
    this.#turn = turn.then(() => {}, (error) => before ?? Promise.reject(error));
    this.#turn.catch(() => {});
  }

  #tell(change) {
    if (change.types.length === 0) return;
    for (const fn of this.#listeners) {
      try {
        fn(change);
      } catch (error) {
        // The write is already kept, so a screen that fails to redraw must not make it look refused.
        console.error(error);
      }
    }
  }

  #context(work, now) {
    return {
      work, now, view: this.#view, user: this.user, timeZone: this.#timeZone, isCopy: this.#isCopy,
      mayMoveOwn: (type, transition) => this.#selfTransitions.has(lower(`${type}/${transition}`)),
    };
  }

  #knownType(name) {
    const type = this.#view.type(name);
    if (!type) throw new StoreError(400, `'${name}' is not a content type of this package.`);
    return type;
  }
}

/** The list says how many entries matched, and whether it holds fewer than that. */
export function withTotals(entries, total) {
  Object.defineProperties(entries, { total: { value: total }, capped: { value: entries.length < total } });
  return entries;
}

/** Refuses a list that was cut off when nobody asked for a part of it. */
export function neverCut(list, limit) {
  if (list.capped && limit === undefined) throw new CutOff();
  return list;
}

function publicEntry({ id, type, data, state, status, createdAt, createdBy, updatedAt, lastModifiedBy, version }) {
  return { id, type, data: structuredClone(plain(data)), state, status, createdAt, createdBy, updatedAt, lastModifiedBy, version };
}

function checkShape(steps) {
  const refuse = (message, step = null) => {
    throw new StoreError(400, message, { step });
  };
  if (!Array.isArray(steps) || steps.length === 0) refuse('At least one step is required.');
  if (steps.length > MAX_STEPS) refuse(`A batch holds at most ${MAX_STEPS} steps.`);
  steps.forEach((step, index) => {
    const op = lower(step.op);
    if (op !== 'create' && op !== 'transition') refuse("Op is 'create' or 'transition'.", index);
    if (!UUID.test(step.id ?? '') || step.id === EMPTY_ID) refuse('Id is required.', index);
    if (op === 'create' && !step.contentType?.trim()) refuse('ContentType is required to create.', index);
    if (op === 'transition' && !step.transition?.trim()) refuse('Transition is required to transition.', index);
    if (step.status != null && !STATUSES.includes(lower(step.status))) refuse('Status is not a valid value.', index);
    if (step.sensitivity != null && !same(step.sensitivity, 'Public')) refuse('Sensitivity other than Public is not supported here.', index);
  });
}

// --- One batch ----------------------------------------------------------------------------------

class Batch {
  constructor(context) {
    Object.assign(this, context);
    this.created = new Set();
  }

  run(steps) {
    return steps.map((step, index) => {
      this.step = index;
      const id = lower(step.id);
      const entry = same(step.op, 'create') ? this.create(id, step) : this.transition(id, step);
      return { index, op: lower(step.op), id, state: entry.state };
    });
  }

  refuse(status, message) {
    throw new StoreError(status, message || NO_REASON, { step: this.step ?? null });
  }

  create(id, step) {
    if (this.created.has(id)) this.refuse(400, 'Id was already used in this batch.');
    this.created.add(id);
    const type = this.view.type(step.contentType);
    if (!this.view.allows(this.user, 'create', step.contentType)) this.refuse(403, FORBIDDEN);
    if (this.work.entry(id)) this.refuse(409, 'Id is already in use.');
    if (!type) this.refuse(400, `'${step.contentType}' is not a content type of this package.`);

    const at = this.now.toISOString();
    const by = this.user.id;
    const entry = {
      id, type: type.name, data: withDefaults(type, this.writable(type, step.data ?? {})), state: type.lifecycle?.initialState ?? null, status: titled(step.status ?? 'Draft'),
      createdAt: at, createdBy: by, updatedAt: at, lastModifiedBy: by, version: 1,
    };
    this.permit('create', type, entry);
    entry.data = this.derive('Save', type, entry, { existing: null });
    if (type.singleton && this.work.count(type.name) > 0) this.refuse(400, `'${type.label}' holds a single entry and already has one. Edit that entry rather than creating another.`);
    this.validate(type, entry, null, step.contentType);
    this.permit('create', type, entry);
    this.number(type, entry);
    entry.data = this.view.compute(type, entry.data);
    this.keep(type, entry, null);
    return entry;
  }

  transition(id, step) {
    const stored = this.work.entry(id);
    if (!stored) this.refuse(404, 'Entry not found.');
    const type = this.view.type(stored.type);
    if (!this.view.allows(this.user, 'read', type.name, { entry: stored })) this.refuse(403, FORBIDDEN);
    if (!type.lifecycle) this.refuse(400, `Content type '${type.name}' declares no lifecycle, so it has no transitions.`);
    const move = type.lifecycle.transitions.find((candidate) => same(candidate.name, step.transition));
    if (!move) {
      const names = type.lifecycle.transitions.map((candidate) => candidate.name).sort().join(', ') || '(none)';
      this.refuse(400, `'${step.transition}' is not a transition on '${type.name}'. Declared transitions: ${names}.`);
    }
    this.permitMove(type, move, stored);
    if (stored.createdBy === this.user.id && !this.mayMoveOwn(type.name, move.name)) this.refuse(403, FORBIDDEN);
    if (!same(move.from, stored.state)) this.refuse(409, `'${move.name}' moves ${move.from} to ${move.to}, and this entry is ${stored.state}.`);

    const sent = this.taken(type, move, step.data ?? {});
    const entry = { ...stored, data: { ...stored.data, ...sent } };
    this.permitMove(type, move, entry);
    this.requireSent(type, move, sent);
    entry.data = this.derive('Transition', type, entry, { existing: stored, transition: move.name, fromState: stored.state });
    this.permitMove(type, move, entry);

    if (Object.keys(entry.data).some((name) => entry.data[name] !== stored.data[name])) {
      this.validate(type, entry, stored.data, type.name);
      entry.data = this.view.compute(type, entry.data);
    }
    entry.state = move.to;
    this.keep(type, this.stamp(entry), stored);
    return entry;
  }

  update(id, data, version) {
    const stored = this.work.entry(id);
    if (Object.keys(data).length === 0) this.refuse(400, 'Data is required');
    if (!stored) this.refuse(404, 'Entry not found.');
    const type = this.view.type(stored.type);
    refuseAppendOnly(this.view, type.name);
    this.permit('update', type, stored);
    const entry = { ...stored, data: this.writable(type, data, stored.data) };
    this.permit('update', type, entry);
    entry.data = this.derive('Save', type, entry, { existing: stored });
    this.permit('update', type, entry);
    this.validate(type, entry, stored.data, type.name);
    if (version && version !== stored.version) this.refuse(412, 'The content has been modified by another user. Please refresh and try again.');

    const number = type.numbering && keyOf(stored.data, type.numbering.field);
    if (number && keyOf(entry.data, number) === undefined) entry.data[number] = stored.data[number];
    entry.data = this.view.compute(type, entry.data);
    this.keep(type, this.stamp(entry), stored);
    return publicEntry(entry);
  }

  /** A field this person does not see is not theirs to write: what was sent is dropped and what is stored stays. */
  writable(type, sent, stored = {}) {
    const withheld = this.view.withheld(this.user, type);
    if (withheld.length === 0) return sent;
    const data = Object.fromEntries(Object.entries(sent).filter(([key]) => !withheld.some((name) => same(name, key))));
    for (const name of withheld) if (Object.hasOwn(stored, name)) data[name] = stored[name];
    return data;
  }

  permit(action, type, entry) {
    if (!this.view.allows(this.user, action, type.name, { entry })) this.refuse(403, FORBIDDEN);
  }

  permitMove(type, move, entry) {
    if (!this.view.allows(this.user, 'transition', type.name, { transition: move.name, entry })) this.refuse(403, FORBIDDEN);
  }

  /** What was sent, under the declared names. A transition that takes no fields ignores what is sent. */
  taken(type, move, sent) {
    const names = [...(move.requiredFields ?? []), ...(move.optionalFields ?? [])].map((name) => type.byName.get(lower(name)).name);
    if (names.length === 0) return {};
    const taken = {};
    const errors = [];
    let others = 0;
    for (const [key, value] of Object.entries(sent)) {
      const name = names.find((candidate) => same(candidate, key));
      if (!name) others++;
      else if (Object.hasOwn(taken, name)) errors.push(`Field '${type.byName.get(lower(name)).label}' (${name}) was sent more than once, ignoring case.`);
      else taken[name] = value;
    }
    if (others > 0) errors.push(`'${move.name}' takes ${names.join(', ')} in data, and ${others} other ${others === 1 ? 'field was' : 'fields were'} sent.`);
    if (errors.length > 0) this.refuse(400, errors.join(' '));
    return taken;
  }

  requireSent(type, move, sent) {
    const errors = (move.requiredFields ?? []).map((name) => type.byName.get(lower(name)))
      .filter((field) => isBlank(sent[field.name]))
      .map((field) => `Field '${field.label}' (${field.name}) is required by the transition '${move.name}'.`);
    if (errors.length > 0) this.refuse(400, errors.join(' '));
  }

  /** Runs the type's rules and gives the data with what they filled in. */
  derive(when, type, entry, { existing, transition = null, fromState = null }) {
    const outcome = this.evaluate(type.rules, when, {
      type: type.name, id: entry.id, data: entry.data, existing, transition, fromState,
      userId: this.user.id, now: this.now, siteTimeZone: this.timeZone, entries: this.work,
    });
    if (!outcome.passed) this.refuse(422, outcome.message);
    const data = { ...entry.data };
    for (const [name, value] of Object.entries(outcome.derived)) data[keyOf(data, name) ?? name] = value;
    return data;
  }

  evaluate(rules, when, context) {
    try {
      return evaluateRules(rules, when, context);
    } catch (error) {
      if (error instanceof UnsupportedRule) this.refuse(422, `This cannot be checked here: ${error.message}`);
      throw error;
    }
  }

  validate(type, entry, existing, sentType) {
    const errors = validateEntry(type, entry.data, { sentType, existing, typeOf: (id) => this.work.entry(id)?.type ?? (this.isCopy ? undefined : null) });
    if (errors.length > 0) this.refuse(400, errors.join(' '));
  }

  /** The next number of the series, whatever the caller sent. A refused batch gives it back. */
  number(type, entry) {
    const rule = type.numbering;
    if (!rule || this.isCopy) return;
    const local = wallClock(this.now, rule.timeZoneId ?? 'UTC').toISOString();
    const period = local.slice(0, { never: 0, yearly: 4, monthly: 7, daily: 10 }[lower(rule.reset ?? 'never')]);
    const value = this.work.next(`type.${lower(type.name)}|${period}`);
    const field = type.byName.get(lower(rule.field)).name;
    for (const key of Object.keys(entry.data)) if (same(key, field)) delete entry.data[key];
    entry.data[field] = `${rule.prefix ?? ''}${period === '' ? '' : `${period}-`}${String(value).padStart(rule.padding ?? 5, '0')}`;
  }

  stamp(entry) {
    return Object.assign(entry, { updatedAt: this.now.toISOString(), lastModifiedBy: this.user.id, version: entry.version + 1 });
  }

  keep(type, entry, before) {
    for (const rule of type.uniqueness) {
      const key = uniqueKey(rule, entry);
      if (key === null || (before && uniqueKey(rule, before) === key)) continue;
      if (this.work.holders(type, rule, key).some((id) => id !== entry.id)) {
        this.refuse(409, `The rule '${rule.name}' on '${type.name}' allows one entry per value${rule.whenState ? ` while ${rule.whenState}` : ''}, and another entry already holds this one.`);
      }
    }
    this.work.put(entry);
  }
}

const titled = (status) => status[0].toUpperCase() + status.slice(1).toLowerCase();
const isBlank = (value) => value === undefined || value === null || (typeof value === 'string' && value.trim() === '') || (Array.isArray(value) && value.length === 0);

/** Refuses an edit in place of a type that no role in the package may update. */
export function refuseAppendOnly(view, typeName) {
  if (!view.editable(typeName)) throw new StoreError(403, `A '${typeName}' is not edited once saved. Void it and post it again.`);
}

function withDefaults(type, sent) {
  const data = { ...sent };
  for (const field of type.fields) {
    if (field.defaultValue !== undefined && field.defaultValue !== null && keyOf(data, field.name) === undefined) data[field.name] = structuredClone(field.defaultValue);
  }
  return data;
}

/** The values a uniqueness rule compares, as one text, or null when the entry is outside the rule. */
function uniqueKey(rule, entry) {
  if (rule.whenState && !same(entry.state, rule.whenState)) return null;
  const parts = [];
  for (const part of rule.parts) {
    let value = part.creator ? entry.createdBy : valueOf(entry.data, part.name);
    if (value === undefined || value === null || value === '') return null;
    if (typeof value === 'string' && part.kind === 'id') value = lower(value).replace(/[{}()-]/g, '');
    if (typeof value === 'string' && part.kind === 'email') value = value.replace(/[A-Z]/g, (letter) => letter.toLowerCase());
    parts.push(typeof value === 'number' || value instanceof Dec ? dec(value).toNumber() : value);
  }
  return JSON.stringify(parts);
}

// --- What the store holds -----------------------------------------------------------------------

/** Everything in memory. Only Work changes it, so that a refused batch can be undone. */
class State {
  entries = new Map();
  byType = new Map();
  counters = new Map();
  answers = new Map();
  holders = new Map();
  seq = 0;
  /** When the newest entry of each type was made, and the types whose entries are out of that order. */
  latest = new Map();
  unsorted = new Set();

  load(records) {
    for (const [key, value] of records) {
      if (key.startsWith('entry:')) this.put(fromRecord(value));
      else if (key.startsWith('counter:')) this.counters.set(key.slice(8), value);
      else if (key.startsWith('answer:')) this.answers.set(key.slice(7), value);
    }
    this.answers = new Map([...this.answers].sort((a, b) => a[1].at - b[1].at));
    for (const entry of this.entries.values()) this.seq = Math.max(this.seq, entry.seq);
  }

  records() {
    return [
      ...[...this.entries.values()].sort((a, b) => a.seq - b.seq).map((entry) => [`entry:${entry.id}`, toRecord(entry)]),
      ...[...this.counters].map(([key, value]) => [`counter:${key}`, value]),
      ...[...this.answers].map(([key, value]) => [`answer:${key}`, value]),
    ];
  }

  entry(id) {
    return this.entries.get(id) ?? null;
  }

  newestFirst(type) {
    const name = lower(type);
    if (this.unsorted.delete(name) && this.byType.has(name)) this.byType.set(name, new Map([...this.byType.get(name)].sort((a, b) => olderFirst(a[1], b[1]))));
    return [...(this.byType.get(name)?.values() ?? [])].reverse();
  }

  put(entry) {
    const name = lower(entry.type);
    const latest = this.latest.get(name);
    if (latest && olderFirst(entry, latest) < 0) this.unsorted.add(name);
    else this.latest.set(name, entry);
    if (!this.byType.has(name)) this.byType.set(name, new Map());
    this.byType.get(name).set(entry.id, entry);
    this.entries.set(entry.id, entry);
  }

  remove(entry) {
    this.entries.delete(entry.id);
    this.byType.get(lower(entry.type)).delete(entry.id);
  }

  /** The ids that hold each value of a uniqueness rule, built the first time the rule is asked about. */
  index(type, rule) {
    const name = `${lower(type.name)}/${rule.name}`;
    if (!this.holders.has(name)) {
      const index = new Map();
      this.holders.set(name, { rule, type: lower(type.name), index });
      for (const entry of this.byType.get(lower(type.name))?.values() ?? []) addHolder(index, uniqueKey(rule, entry), entry.id);
    }
    return this.holders.get(name).index;
  }

  reindex(typeName, before, after) {
    for (const { rule, type, index } of this.holders.values()) {
      if (type !== lower(typeName)) continue;
      if (before) index.get(uniqueKey(rule, before))?.delete(before.id);
      if (after) addHolder(index, uniqueKey(rule, after), after.id);
    }
  }
}

const olderFirst = (a, b) => (a.createdAt < b.createdAt ? -1 : a.createdAt > b.createdAt ? 1 : a.seq - b.seq);

function addHolder(index, key, id) {
  if (key === null) return;
  if (!index.has(key)) index.set(key, new Set());
  index.get(key).add(id);
}

/** One write's changes, and how to take them back. It is also what the rules read other entries through. */
class Work {
  #state;
  #view;
  #undo = [];
  #records = new Map();
  #touched = new Map();

  constructor(state, view) {
    this.#state = state;
    this.#view = view;
  }

  entry(id) {
    return this.#state.entry(id);
  }

  get(id) {
    return this.#state.entry(id);
  }

  ofType(name) {
    return [...(this.#state.byType.get(lower(name))?.values() ?? [])];
  }

  count(name) {
    return this.#state.byType.get(lower(name))?.size ?? 0;
  }

  initialState(name) {
    return this.#view.type(name)?.lifecycle?.initialState ?? '';
  }

  holders(type, rule, key) {
    return [...(this.#state.index(type, rule).get(key) ?? [])];
  }

  put(entry) {
    const before = this.#state.entry(entry.id);
    entry.seq = before ? before.seq : ++this.#state.seq;
    this.#state.put(entry);
    this.#state.reindex(entry.type, before, entry);
    this.#undo.push(() => {
      if (before) this.#state.put(before);
      else this.#state.remove(entry);
      this.#state.reindex(entry.type, entry, before);
    });
    this.#records.set(`entry:${entry.id}`, entry);
    this.#touched.set(entry.id, entry.type);
  }

  remove(id) {
    const before = this.#state.entry(id);
    if (!before) return;
    this.#state.remove(before);
    this.#state.reindex(before.type, before, null);
    this.#undo.push(() => {
      this.#state.put(before);
      this.#state.unsorted.add(lower(before.type));
      this.#state.reindex(before.type, null, before);
    });
    this.#records.set(`entry:${id}`, undefined);
    this.#touched.set(id, before.type);
  }

  next(series) {
    const last = this.#state.counters.get(series);
    this.#set(this.#state.counters, 'counter:', series, (last ?? 0) + 1);
    return (last ?? 0) + 1;
  }

  /** The answer this key was given before, null for a key not seen. */
  answerTo(userId, key, body, now) {
    this.#forgetOld(now);
    const known = this.#state.answers.get(`${userId}:${key}`);
    if (!known) return null;
    if (known.body !== body) throw new StoreError(422, 'This Idempotency-Key was already used for a different request.');
    return { ...structuredClone(known.answer), replayed: true };
  }

  remember(userId, key, body, answer, now) {
    this.#set(this.#state.answers, 'answer:', `${userId}:${key}`, { body, answer: structuredClone(answer), at: now.getTime() });
  }

  #forgetOld(now) {
    for (const [key, { at }] of this.#state.answers) {
      if (now.getTime() - at < KEY_KEPT_MS) break;
      const known = this.#state.answers.get(key);
      this.#state.answers.delete(key);
      this.#undo.push(() => this.#state.answers.set(key, known));
      this.#records.set(`answer:${key}`, undefined);
    }
  }

  #set(map, prefix, key, value) {
    const [had, before] = [map.has(key), map.get(key)];
    map.set(key, value);
    this.#undo.push(() => (had ? map.set(key, before) : map.delete(key)));
    this.#records.set(`${prefix}${key}`, value);
  }

  undo() {
    for (const step of this.#undo.reverse()) step();
    this.#undo = [];
  }

  changed() {
    return this.#records.size > 0;
  }

  records() {
    const put = [];
    const remove = [];
    for (const [key, value] of this.#records) {
      if (value === undefined) remove.push(key);
      else put.push([key, key.startsWith('entry:') ? toRecord(value) : value]);
    }
    return { put, remove };
  }

  touched() {
    return { ids: [...this.#touched.keys()], types: [...new Set(this.#touched.values())] };
  }
}

/** A computed number keeps every digit and its scale, which a JSON number would lose, so its text is kept beside it. */
function toRecord(entry) {
  const exact = Object.fromEntries(Object.entries(entry.data).filter(([, value]) => value instanceof Dec).map(([key, value]) => [key, value.toString()]));
  return { ...entry, data: plain(entry.data), ...(Object.keys(exact).length > 0 && { exact }) };
}

function fromRecord({ exact = {}, ...entry }) {
  return { ...entry, data: { ...entry.data, ...Object.fromEntries(Object.entries(exact).map(([key, text]) => [key, dec(text)])) } };
}
