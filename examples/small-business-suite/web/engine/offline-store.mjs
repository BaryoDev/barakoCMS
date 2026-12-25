// An ApiStore that keeps working without internet.
//
//   const store = new OfflineStore(api, { packageDocument, persistence, clock, selfTransitions, timeZone });
//
// Every batch is written to the device before it is sent, and leaves the queue only when the server has answered it, so
// a tab that closes at any moment loses nothing. It is always sent as the same text under the same Idempotency-Key, so
// the server posts it once however often it is sent.
//
// Reads come from the server and fall back to the copy on this device. A list then has fromDevice set. An entry with
// changes still to be sent has pending set, and no number yet: the server numbers it.
//
// Without internet a batch is checked here first, and a refused one is thrown to the caller and not queued. The server
// has the last word. What it refuses stays in the queue as a conflict with the reason, its effect is taken out of the
// lists, and batches that build on it wait and are in no list either: the answer to a new one says behind. A person then
// calls retry(key), revise(key, change) or discard(key, note).
//
// What is on the device belongs to the person who signed in. The shell calls belongTo(user id) at a sign-in and
// belongTo(null) at a sign-out. Everything that was read is then removed, and only what waits to be sent stays. The next
// person is told whose entries wait, not what is in them, unless their role is one of the supervisors. The fields in
// personal, ['customer.IdNumber'], are taken out of what waits too, so name only those an entry is accepted without. Those
// in needed stay in what waits, and go when an entry is taken out for good.
//
//   store.queue()       [{ key, at, user, steps, status, message, waitsFor, tried }]  status: waiting, conflict, blocked, other
//                       tried: it was sent and no answer came, so the server may have it. It is sent again as it was until the server says
//                       yes or no, and nobody can take it out before that.
//   store.history()     the discarded batches, with who discarded them, when and why
//   store.sync()        sends what waits; also called by itself after a batch and after a lost connection
//   store.on('change' | 'queue', fn)
//
// The persistence belongs to one tenant on one device.

import { CutOff, lower, PackageView, plain, same, StoreError } from './package.mjs';
import { LocalStore, MemoryPersistence, withTotals } from './local-store.mjs';
import { conditionsOf, meets } from './filters.mjs';
import { deepEqual } from './validate.mjs';

const UUID = /[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}/gi;
const RETRY_MS = [2_000, 5_000, 15_000, 30_000];
const REFRESH_ONE_BY_ONE = 8;
const REFRESH_PAGES = 1_000;
const SEND_ROUNDS = 3;
const NEEDS_CONNECTION = 'This needs a connection.';

/** Keeps a copy the queue is applied to. The copy is rebuilt from the cache, so it is not stored itself. */
const NOWHERE = { load: async () => [], commit: async () => {}, clear: async () => {} };

export class OfflineStore {
  #api;
  #packages;
  #persistence;
  #clock;
  #copyOptions;
  #schedule;
  #copy;
  #supervisors;
  #personal;
  #needed;
  #reader;
  #sitting = 0;
  #cache = new Map();
  /** How far back this device holds every entry of a type: { since, upTo }, moments of writing. '' is from the beginning. */
  #whole = new Map();
  #answered = new Set();
  #unread = new Set();
  #queue = [];
  #log = [];
  #waiters = new Map();
  #listeners = { change: new Set(), queue: new Set() };
  #online = true;
  #slow = false;
  #needsSignIn = false;
  #seq = 0;
  #moment = 0;
  #failures = 0;
  #losses = 0;
  #changed = new Map();
  #timer = null;
  #closed = false;
  #sending = null;
  #following = null;
  #turn;

  constructor(api, { packageDocument, persistence = new MemoryPersistence(), clock = () => new Date(), selfTransitions = {}, timeZone = 'UTC', supervisors = [], personal = [], needed = [], schedule = (fn, ms) => setTimeout(fn, ms) } = {}) {
    this.#api = api;
    this.#packages = packageDocument instanceof PackageView ? packageDocument : new PackageView(packageDocument);
    this.#persistence = persistence;
    this.#clock = clock;
    this.#copyOptions = { persistence: NOWHERE, clock, selfTransitions, timeZone, isCopy: true };
    this.#schedule = schedule;
    this.#supervisors = supervisors;
    this.#personal = personal;
    this.#needed = needed;
    this.#turn = this.#load();
    this.#turn.catch(() => {});
  }

  get user() {
    return this.#api.user;
  }

  /** online: the last request reached the server. slow: it did reach it, but no answer came in time. needsSignIn: the queue waits for its user to sign in again. others: entries of other people. */
  get status() {
    const own = this.#queue.filter((item) => this.#isOwn(item));
    const refused = this.#queue.filter((item) => item.refused && this.#mayHandle(item));
    const slow = this.#slow || own.some((item) => item.slow);
    return { online: this.#online, slow, needsSignIn: this.#needsSignIn, waiting: own.filter((item) => !item.refused).length, conflicts: refused.length, others: this.#queue.filter((item) => !this.#isOwn(item)).length };
  }

  /** How far the clock of this device is ahead of the server's, as the ApiStore last saw it, or null when it does not know. */
  get clockAhead() {
    return this.#api.clockAhead ?? null;
  }

  /** Keeps nothing that was read by anybody but this person, and nothing at all for null. */
  async belongTo(userId) {
    await this.#ready();
    await this.#exclusively(async () => {
      if (userId !== null && userId === this.#reader) return;
      this.#sitting++;
      this.#reader = userId;
      const stripped = this.#queue.filter((item) => this.#strip(item));
      const logs = this.#log.filter((entry) => this.#withoutPersonal(entry.steps, this.#neverSent()));
      await this.#persistence.commit({ put: [['reader', userId], ...stripped.map(queueRecord), ...logs.map((entry) => [`log:${pad(entry.seq)}`, entry])], remove: [...[...this.#cache.keys()].map((id) => `cache:${id}`), ...[...this.#whole.keys()].map((name) => `whole:${name}`)] });
      this.#cache.clear();
      this.#whole.clear();
      this.#answered.clear();
      this.#unread.clear();
      this.#changed.clear();
      await this.#rebuild();
    });
    this.#tell();
  }

  /** One that was sent without an answer may be on the server, and has to be sent again exactly as it was. */
  #strip(item) {
    if (item.tries > 0 && !item.refused) return false;
    const { steps } = JSON.parse(item.body);
    if (!this.#withoutPersonal(steps)) return false;
    Object.assign(item, { key: crypto.randomUUID(), body: JSON.stringify({ steps }) });
    return true;
  }

  #neverSent() {
    return [...this.#personal, ...this.#needed];
  }

  /** Whether there was anything to take out. */
  #withoutPersonal(steps, names = this.#personal) {
    let found = false;
    const typeOf = (step) => step.contentType ?? this.#cache.get(lower(step.id))?.type;
    for (const step of steps) {
      for (const [type, name] of names.map((one) => one.split('.'))) {
        if (step.data && name in step.data && same(typeOf(step) ?? type, type)) found = delete step.data[name];
      }
    }
    return found;
  }

  #isOwn(item) {
    return item.user.id === this.user?.id;
  }

  /** The person who made it, or a supervisor. */
  #mayHandle(item) {
    return this.#isOwn(item) || (this.user?.roles ?? []).some((role) => this.#supervisors.includes(role));
  }

  // Writing

  async batch(steps, { key = crypto.randomUUID() } = {}) {
    const body = JSON.stringify({ steps });
    await this.#ready();
    if (!this.user) throw new StoreError(401, 'Please sign in first.');
    const item = {
      key, body, user: { id: this.user.id, name: this.user.name, roles: this.user.roles }, at: this.#clock().toISOString(), tries: 0, ...idsOf(JSON.parse(body).steps),
    };
    const direct = this.#online && !this.#queue.some((other) => (other.refused || other.busy || !this.#isOwn(other) ? dependsOn(item, other) : !other.direct));
    item.direct = direct;
    let answer;
    const known = await this.#exclusively(async () => {
      const before = this.#queue.find((other) => other.key === key && other.user.id === item.user.id);
      if (before) return before;
      if (!direct) answer = await this.#show(item);
      await this.#enqueue(item);
      if (!direct && this.#blockers(isRefused).has(item)) await this.#setApart(item, answer);
      return null;
    });
    if (known) return this.#answerAgain(known, body);
    if (direct) return this.#sendNow(item);
    this.#syncSoon();
    return { ...answer, queued: true };
  }

  /** Changes master data in place. It needs the server, because two devices must not each overwrite the other. */
  async update(id, data, options) {
    await this.#ready();
    if (this.#queue.some((item) => item.writes.includes(lower(id)))) throw new StoreError(409, 'This entry has changes that are still to be sent.');
    const sitting = this.#sitting;
    try {
      const entry = await this.#reach(() => this.#api.update(id, data, options));
      await this.#remember([entry], [], sitting);
      return entry;
    } catch (error) {
      if (error.offline) throw new StoreError(0, NEEDS_CONNECTION, { offline: true, cause: error });
      throw error;
    }
  }

  /** Sends steps nobody waits for, such as a sum kept for later. Without a connection it fails, and nothing is left in the queue. */
  async batchNow(steps, options) {
    await this.#ready();
    return this.#reach(() => this.#api.batch(steps, options));
  }

  // Reading

  async list(typeName, { where = {}, state, limit, oldest = false, upTo } = {}) {
    await this.#ready();
    const query = { where, state, limit, ...(oldest && { oldest }), ...(upTo && { upTo }) };
    const from = await this.#fetched(() => this.#fetchList(typeName, query));
    this.#copy.user = this.user;
    const local = await this.#copy.list(typeName, query);
    if (from === null && !this.#holdsAll(typeName, query)) return this.#partly(typeName, local, limit);
    const pending = this.#pendingIds();
    const found = local.map((entry) => (pending.has(entry.id) ? { ...entry, pending: true } : entry));
    const total = from?.capped ? Math.max(from.total, found.length + 1) : local.total;
    return Object.defineProperty(withTotals(found, total), 'fromDevice', { value: from === null });
  }

  async get(id) {
    await this.#ready();
    const wanted = lower(id);
    this.#copy.user = this.user;
    if (this.#pendingIds().has(wanted)) return { ...await this.#copy.get(wanted), pending: true };
    const sitting = this.#sitting;
    const from = await this.#fetched(async () => {
      const entry = await this.#api.get(wanted);
      await this.#remember(entry ? [entry] : [], entry ? [] : [wanted], sitting);
      return { found: entry !== null };
    });
    const entry = await this.#copy.get(wanted);
    if (!from && !entry) throw new StoreError(0, 'This entry is not on this device, and the server could not be reached.', { offline: true });
    return entry;
  }

  /** Without a connection a list of which older entries are missing is refused like one that is cut off, unless a part of it was asked for. */
  #partly(typeName, local, limit) {
    if (limit === undefined) throw new CutOff('This device has no connection and does not hold all the entries this needs. Try again when it is connected.', { onDevice: true });
    const pending = this.#pendingIds();
    const found = local.map((entry) => (pending.has(entry.id) ? { ...entry, pending: true } : entry));
    return Object.defineProperty(withTotals(found, Math.max(local.total, found.length + 1)), 'fromDevice', { value: true });
  }

  /** Brings lists onto the device for later: prepare([{ type, where, state, limit }]). */
  async prepare(lists) {
    for (const { type, ...options } of lists) await this.list(type, options);
  }

  preview(typeName, data) {
    return this.#api.preview(typeName, data);
  }

  definition(typeName) {
    return this.#api.definition(typeName);
  }

  can(action, typeName, transition) {
    return this.#api.can(action, typeName, transition);
  }

  on(event, fn) {
    const listeners = this.#listeners[event];
    if (!listeners) throw new TypeError(`A store has no event '${event}'.`);
    listeners.add(fn);
    return () => listeners.delete(fn);
  }

  // The queue

  queue() {
    const blockers = this.#blockers();
    return this.#queue.map((item) => (!this.#mayHandle(item) ? { key: item.key, at: item.at, user: { id: item.user.id, name: item.user.name }, steps: [], status: 'other', message: null, waitsFor: null, tried: false } : {
      key: item.key, at: item.at, user: { id: item.user.id, name: item.user.name }, steps: JSON.parse(item.body).steps,
      status: item.refused ? 'conflict' : blockers.has(item) ? 'blocked' : 'waiting',
      message: item.refused?.message ?? item.note ?? null, httpStatus: item.refused?.status ?? null, step: item.refused?.step ?? null, waitsFor: blockers.get(item)?.key ?? null,
      tried: isUnanswered(item),
    }));
  }

  history() {
    return structuredClone(this.#log.filter((entry) => this.#mayHandle(entry)));
  }

  async retry(key) {
    await this.#ready();
    // Only its own person sends an entry, so a supervisor who sends it again makes it theirs.
    if (!this.#isOwn(this.#inHand(key))) return this.revise(key, (steps) => steps);
    await this.#exclusively(async () => {
      const item = this.#inHand(key);
      delete item.refused;
      await this.#persistence.commit({ put: [queueRecord(item)] });
      await this.#rebuild();
    });
    this.#tell();
    return this.sync();
  }

  /**
   * Enters a refused batch again as change(steps) returns it, under a new key and in the name of the person who is here
   * now. It keeps its place and its ids, so what builds on it still does.
   */
  async revise(key, change) {
    await this.#ready();
    await this.#exclusively(async () => {
      const item = this.#inHand(key);
      const { id, name, roles } = this.user;
      const body = JSON.stringify({ steps: change(JSON.parse(item.body).steps) });
      const next = { ...item, key: crypto.randomUUID(), body, user: { id, name, roles }, tries: isUnanswered(item) ? item.tries : 0, ...idsOf(JSON.parse(body).steps) };
      delete next.refused;
      delete next.busy;
      delete next.slow;
      await this.#persistence.commit({ put: [queueRecord(next)] });
      this.#queue[this.#queue.indexOf(item)] = next;
      await this.#rebuild();
    });
    this.#tell();
    return this.sync();
  }

  async discard(key, note = '') {
    await this.#ready();
    await this.#exclusively(async () => {
      const item = this.#inHand(key);
      if (isUnanswered(item)) throw new StoreError(409, 'The server may have saved this one already, so it cannot be taken out. Send it in your name: it is saved once, or you are told why not.');
      const entry = { seq: item.seq, key, at: item.at, user: { id: item.user.id, name: item.user.name }, steps: JSON.parse(item.body).steps, reason: item.refused ?? { message: 'Not sent' }, discardedAt: this.#clock().toISOString(), discardedBy: { id: this.user.id, name: this.user.name }, note };
      this.#withoutPersonal(entry.steps, this.#neverSent());
      await this.#persistence.commit({ put: [[`log:${pad(item.seq)}`, entry]], remove: [queueRecord(item)[0]] });
      this.#log.push(entry);
      this.#queue.splice(this.#queue.indexOf(item), 1);
      await this.#rebuild();
    });
    this.#tell();
    this.#syncSoon();
  }

  /** Sends what waits, oldest first, one at a time. Resolves when nothing more can be sent now. */
  sync() {
    if (!this.#sending) return this.#startSending();
    // The run under way may already be past what the caller wants sent, so one more follows it.
    this.#following ??= this.#sending.catch(() => {}).then(() => {
      this.#following = null;
      return this.#sending ?? this.#startSending();
    });
    return this.#following;
  }

  #startSending() {
    this.#sending = this.#sendAll().catch((error) => {
      this.#tellSent();
      // What was being sent is still queued on the device, so it is tried again.
      this.#later();
      throw error;
    }).finally(() => {
      this.#sending = null;
    });
    return this.#sending;
  }

  #syncSoon() {
    this.sync().catch((error) => console.error(error));
  }

  /** Starts no more sending. What is queued stays on the device. */
  close() {
    clearTimeout(this.#timer);
    this.#timer = null;
    this.#closed = true;
  }

  // Sending

  async #sendAll() {
    await this.#ready();
    clearTimeout(this.#timer);
    this.#timer = null;
    let again = true;
    const asked = new Set();
    while (again && !this.#closed) {
      const blockers = this.#blockers();
      const item = this.#queue.find((candidate) => !candidate.refused && !asked.has(candidate) && !blockers.has(candidate) && candidate.user.id === this.user?.id);
      if (!item && !this.#online) await this.#reach(() => this.#api.probe()).catch(() => {});
      asked.add(item);
      again = item !== undefined && await this.#sendOne(item);
    }
    this.#tellSent();
    if (this.#online && !this.#needsSignIn) await this.#refreshStale().catch((error) => {
      // Everything was sent. Only reading it back failed, and that is tried again.
      if (!(error instanceof StoreError)) throw error;
      this.#later();
    });
  }

  /** Whether the next one may be sent. */
  async #sendOne(item) {
    const lostBefore = item.tries > 0;
    item.tries++;
    if (item.tries === 1) await this.#persistence.commit({ put: [queueRecord(item)] });
    if (this.#closed) return false;
    try {
      const answer = await this.#reach(() => this.#api.send(item.body, item.key));
      await this.#committed(item, answer);
      return true;
    } catch (error) {
      if (!(error instanceof StoreError)) throw error;
      return this.#notSaved(item, error, lostBefore);
    }
  }

  async #notSaved(item, error, lostBefore) {
    const isNews = !error.offline && error.status !== 401;
    try {
      if (isAnsweredAlready(error) || (lostBefore && isNews && await this.#isStored(item))) {
        await this.#committed(item, null);
        return true;
      }
    } catch (unread) {
      if (!(unread instanceof StoreError)) throw unread;
      // Whether it is there could not be read, so nothing may be said about it yet.
      await this.#postpone(item, unread);
      return false;
    }
    if (isRefusal(error)) await this.#refuse(item, error);
    else if (isBusy(error)) await this.#putAside(item);
    else {
      await this.#postpone(item, error);
      return false;
    }
    return true;
  }

  /** The server still works on an earlier try of this one. What does not build on it goes ahead meanwhile. */
  async #putAside(item) {
    item.busy = (item.busy ?? 0) + 1;
    item.slow = true;
    if (item.direct) await this.#exclusively(async () => {
      item.direct = false;
      await this.#showOrNote(item);
    });
    this.#settle(item, (waiter) => waiter.resolve(queuedAnswer(item)));
    this.#moved(item);
    this.#later(item.busy);
  }

  async #committed(item, answer) {
    await this.#exclusively(async () => {
      // The person who sent it may have signed out meanwhile, and then nothing of it stays here.
      const kept = this.#isOwn(item);
      if (kept && !item.shown) await this.#showOrNote(item);
      if (kept && !item.shown) for (const id of item.writes) this.#unread.add(id);
      const copies = [];
      for (const id of kept ? item.writes : []) {
        const entry = await this.#copy.get(id).catch(() => null);
        if (entry) copies.push({ ...entry, version: (this.#cache.get(id)?.version ?? 0) + 1, stale: true });
      }
      await this.#persistence.commit({ put: copies.map((entry) => [`cache:${entry.id}`, entry]), remove: [queueRecord(item)[0]] });
      for (const entry of copies) this.#cache.set(entry.id, { ...entry, moment: ++this.#moment });
      this.#queue.splice(this.#queue.indexOf(item), 1);
    });
    this.#settle(item, (waiter) => waiter.resolve(answer ?? { steps: stepsOf(item), replayed: true }));
    this.#moved(item);
  }

  async #refuse(item, error) {
    const waiter = this.#waiters.get(item);
    await this.#exclusively(async () => {
      if (waiter) {
        // The caller is still here and is told, so there is nothing to keep for later.
        await this.#persistence.commit({ remove: [queueRecord(item)[0]] });
        this.#queue.splice(this.#queue.indexOf(item), 1);
        return;
      }
      delete item.busy;
      delete item.slow;
      item.refused = { status: error.status, step: error.step, message: error.message };
      item.direct = false;
      await this.#persistence.commit({ put: [queueRecord(item)] });
      await this.#rebuild();
    });
    this.#settle(item, (waiting) => waiting.reject(error));
    this.#moved(item);
  }

  async #postpone(item, error) {
    this.#needsSignIn = error.status === 401;
    item.slow = isTooSlow(error);
    await this.#stopWaiting();
    this.#moved(item);
    if (!this.#needsSignIn) this.#later();
  }

  /** The callers still waiting for an answer are told that their batches are queued, which they are. */
  async #stopWaiting() {
    await this.#exclusively(async () => {
      for (const item of this.#queue.filter((other) => other.direct)) {
        item.direct = false;
        await this.#showOrNote(item);
      }
    });
    for (const item of [...this.#waiters.keys()]) this.#settle(item, (waiter) => waiter.resolve(queuedAnswer(item)));
  }

  #later(count = ++this.#failures) {
    if (this.#timer !== null || this.#closed) return;
    const wait = RETRY_MS[Math.min(count, RETRY_MS.length) - 1];
    this.#timer = this.#schedule(() => {
      this.#timer = null;
      this.#syncSoon();
    }, wait);
    this.#timer?.unref?.();
  }

  #sendNow(item) {
    return new Promise((resolve, reject) => {
      this.#waiters.set(item, { resolve, reject });
      this.#sendUntilAnswered(item);
    });
  }

  /** A send that is already running may have looked at the queue before this item was in it. */
  async #sendUntilAnswered(item) {
    for (let round = 0; round < SEND_ROUNDS && this.#waiters.has(item); round++) await this.sync().catch((error) => console.error(error));
    if (this.#waiters.has(item)) await this.#stopWaiting();
  }

  #settle(item, act) {
    const waiter = this.#waiters.get(item);
    this.#waiters.delete(item);
    if (waiter) act(waiter);
  }

  async #answerAgain(item, body) {
    if (item.body !== body) throw new StoreError(422, 'This Idempotency-Key was already used for a different request.');
    if (item.refused) throw new StoreError(item.refused.status, item.refused.message, { step: item.refused.step });
    return queuedAnswer(item);
  }

  /** Whether an earlier try went through although its answer was lost. */
  async #isStored(item) {
    const { steps } = JSON.parse(item.body);
    // The ids are made here and a batch is kept as a whole, so the first new entry that is there says that all of it is. What others did to it
    // since then does not count.
    for (const step of steps.filter(({ op }) => same(op, 'create'))) {
      const entry = await this.#reach(() => this.#api.get(step.id)).catch(unreadable);
      if (entry) return true;
      if (entry === null) return false;
    }
    const entries = new Map();
    for (const id of item.writes) entries.set(id, await this.#reach(() => this.#api.get(id)).catch(unreadable) ?? null);
    const lastMove = new Map(steps.filter((step) => same(step.op, 'transition')).map((step) => [lower(step.id), step]));
    return steps.every((step) => {
      const entry = entries.get(lower(step.id));
      if (!entry) return false;
      const type = this.#packages.type(entry.type);
      if (same(step.op, 'transition')) {
        const move = type?.lifecycle?.transitions.find((candidate) => same(candidate.name, step.transition));
        return entry.lastModifiedBy === item.user.id && (lastMove.get(entry.id) !== step || same(entry.state, move?.to));
      }
      const numbered = type?.numbering?.field;
      return same(entry.type, step.contentType) && Object.entries(step.data ?? {})
        .every(([name, value]) => same(name, numbered) || lastMove.has(entry.id) || deepEqual(entry.data[name] ?? null, value));
    });
  }

  // What the queue changes on this device

  /** Applies the batch to the copy, as the person who made it. */
  async #show(item) {
    this.#copy.user = item.user;
    const answer = await this.#copy.batch(JSON.parse(item.body).steps);
    item.shown = true;
    return answer;
  }

  /** A batch that may already be on the server is kept whatever the check here says. */
  async #showOrNote(item) {
    try {
      await this.#show(item);
      delete item.note;
    } catch (error) {
      if (!(error instanceof StoreError)) throw error;
      item.shown = false;
      item.note = `Not shown in the lists yet: ${error.message}`;
    }
  }

  /** It was checked against what is here. While the entry it builds on stands refused it is in no list, as after a reload. */
  async #setApart(item, answer) {
    answer.behind = true;
    await this.#rebuild();
  }

  async #rebuild() {
    this.#copy = new LocalStore(this.#packages, { ...this.#copyOptions, user: this.user });
    await this.#copy.adopt({ put: [...this.#cache.values()].map(bare) });
    const blockers = this.#blockers(isRefused);
    for (const item of this.#queue) {
      item.shown = false;
      if (this.#mayHandle(item) && !item.refused && !blockers.has(item) && !item.direct) await this.#showOrNote(item);
    }
  }

  /** Each waiting batch that builds on one that is not going through, and which one. */
  #blockers(isStuck = (item) => item.refused || item.busy) {
    const blockers = new Map();
    const stuck = [];
    for (const item of this.#queue) {
      const blocker = item.refused ? null : stuck.find((earlier) => dependsOn(item, earlier));
      if (blocker) blockers.set(item, blocker);
      if (blocker || isStuck(item) || item.user.id !== this.user?.id) stuck.push(item);
    }
    return blockers;
  }

  /** The entries whose shown state is ahead of the server's. */
  #pendingIds() {
    return new Set(this.#queue.filter((item) => item.shown).flatMap((item) => item.writes));
  }

  /** What a person can decide about: their own once the server refused it, and for a supervisor all that others left here. */
  #inHand(key) {
    const item = this.#queue.find((candidate) => candidate.key === key);
    if (!item) throw new StoreError(404, 'This batch is no longer in the queue.');
    if (!this.#mayHandle(item)) throw new StoreError(403, `Only ${item.user.name} or a supervisor may do this.`);
    if (!item.refused && this.#isOwn(item)) throw new StoreError(409, 'The server has not refused this batch.');
    return item;
  }

  // What the server holds, on this device

  async #fetchList(typeName, options) {
    const began = this.#moment;
    const sitting = this.#sitting;
    const fetched = await this.#api.list(typeName, options);
    const listed = new Set(fetched.map((entry) => entry.id));
    const gone = fetched.capped ? [] : (await this.#matchingCache(typeName, options)).filter((entry) => !listed.has(entry.id) && entry.moment <= began).map((entry) => entry.id);
    await this.#remember(fetched, gone, sitting);
    if (sitting === this.#sitting) await this.#noteWhole(typeName, options, fetched);
    return fetched;
  }

  async #noteWhole(typeName, { where = {}, state, oldest }, fetched) {
    if (!fetched.capped) this.#answered.add(askedAs(typeName, { where, state }));
    if (state !== undefined || oldest || Object.keys(where).length > 0) return;
    const name = lower(typeName);
    const before = this.#whole.get(name);
    const [first, last] = [fetched[0]?.createdAt ?? '', fetched.at(-1)?.createdAt ?? ''];
    const since = !fetched.capped ? '' : before && last <= before.upTo ? before.since : last;
    const now = { since, upTo: first > (before?.upTo ?? '') ? first : before?.upTo ?? '' };
    if (before?.since === now.since && before.upTo === now.upTo) return;
    this.#whole.set(name, now);
    await this.#persistence.commit({ put: [[`whole:${name}`, now]] });
  }

  /**
   * Whether every entry a list asks for is on this device. Where only the newest were taken along, that is known of a day after the oldest
   * of them, of what belongs to an entry written after it, and of what the server answered in full before.
   */
  #holdsAll(typeName, { where = {}, state }) {
    const since = this.#whole.get(lower(typeName))?.since;
    if (!since || [state, undefined].some((one) => this.#answered.has(askedAs(typeName, { where, state: one })))) return true;
    return conditionsOf(this.#packages.type(typeName), where).some(({ name, op, value }) => {
      if (WRITTEN_ON.has(name)) return ['is', 'eq', 'gt', 'gte'].includes(op) && String(value).slice(0, 10) > since.slice(0, 10);
      if (!['is', 'eq'].includes(op)) return false;
      const named = this.#cache.get(lower(String(value)));
      return this.#pendingIds().has(lower(String(value))) || (named !== undefined && named.createdAt >= since);
    });
  }

  #matchingCache(typeName, { where = {}, state }) {
    const wanted = conditionsOf(this.#packages.type(typeName), where);
    return [...this.#cache.values()].filter((entry) => same(entry.type, typeName) && (state === undefined || same(entry.state, state)) && meets(entry.data, wanted));
  }

  /** Keeps what the server sent, unless this device already knows something newer, or the person who asked has left. */
  async #remember(entries, gone, sitting) {
    await this.#exclusively(async () => {
      if (sitting !== this.#sitting) return;
      const newer = entries.filter((entry) => entry.version >= (this.#cache.get(entry.id)?.version ?? 0) && !this.#isSame(entry))
        .map((entry) => ({ ...entry, createdBy: entry.createdBy ?? this.#cache.get(entry.id)?.createdBy ?? null }));
      if (newer.length + gone.length === 0) return;
      await this.#persistence.commit({ put: newer.map((entry) => [`cache:${entry.id}`, entry]), remove: gone.map((id) => `cache:${id}`) });
      for (const entry of newer) this.#cache.set(entry.id, { ...entry, moment: ++this.#moment });
      for (const id of gone) this.#cache.delete(id);
      for (const id of [...newer.map((entry) => entry.id), ...gone]) this.#unread.delete(id);
      const pending = this.#pendingIds();
      await this.#copy.adopt({ put: newer.filter((entry) => !pending.has(entry.id)).map(bare), remove: gone.filter((id) => !pending.has(id)) });
    });
  }

  #isSame(entry) {
    const known = this.#cache.get(entry.id);
    return known !== undefined && !known.stale && known.version === entry.version;
  }

  /** Reads back what was sent, for the numbers the server gave. */
  async #refreshStale() {
    const sitting = this.#sitting;
    const pending = this.#pendingIds();
    const stale = [...this.#cache.values()].filter((entry) => entry.stale && !pending.has(entry.id));
    const unread = [...this.#unread].filter((id) => !this.#cache.has(id));
    if (stale.length + unread.length === 0) return;
    for (const type of new Set(stale.map((entry) => entry.type))) {
      if (stale.filter((entry) => entry.type === type).length <= REFRESH_ONE_BY_ONE) continue;
      const newest = await this.#reach(() => this.#api.list(type, { limit: REFRESH_PAGES }));
      await this.#remember(newest, [], sitting);
    }
    const left = [...stale.map((entry) => entry.id).filter((id) => this.#cache.get(id)?.stale), ...unread];
    while (left.length > 0) {
      const ids = left.splice(0, REFRESH_ONE_BY_ONE);
      const read = await Promise.all(ids.map((id) => this.#reach(() => this.#api.get(id)).catch(unreadable)));
      await this.#remember(read.filter(Boolean), ids.filter((_, index) => !read[index]), sitting);
    }
    this.#tellChange(stale);
  }

  // Connection and turns

  /** Asks the server, or answers null when it cannot be reached. */
  async #fetched(ask) {
    if (!this.#online) return null;
    try {
      return await this.#reach(ask);
    } catch (error) {
      if (error instanceof StoreError && isPassing(error)) return null;
      throw error;
    }
  }

  /** An answer to something asked before the connection was last lost says nothing about now. */
  async #reach(ask) {
    const losses = this.#losses;
    try {
      const answer = await ask();
      this.#slow = false;
      if (losses === this.#losses) this.#seen(true);
      this.#needsSignIn = false;
      return answer;
    } catch (error) {
      if (error instanceof StoreError) {
        this.#slow = isTooSlow(error);
        this.#seen(!isPassing(error));
      }
      throw error;
    }
  }

  #seen(online) {
    const changed = this.#online !== online;
    this.#online = online;
    if (online) this.#failures = 0;
    else {
      this.#losses++;
      this.#later();
    }
    if (changed) this.#emit('queue', this.status);
  }

  #ready() {
    return this.#turn;
  }

  /** One change of the queue and the copies at a time. */
  #exclusively(work) {
    const before = this.#turn;
    const turn = before.then(work);
    this.#turn = turn.then(() => {}, () => {});
    return turn;
  }

  async #enqueue(item) {
    item.seq = ++this.#seq;
    try {
      await this.#persistence.commit({ put: [queueRecord(item)] });
    } catch (cause) {
      if (item.shown) await this.#rebuild();
      throw new StoreError(500, `Nothing was saved, because this device refused to store it: ${cause?.message ?? cause}`, { cause });
    }
    this.#queue.push(item);
    if (item.shown) this.#tell(item);
  }

  async #load() {
    const records = await this.#persistence.load();
    this.#reader = records.find(([key]) => key === 'reader')?.[1];
    const tenant = records.find(([key]) => key === 'tenant')?.[1];
    if (tenant !== undefined && tenant !== this.#api.tenant) throw new StoreError(409, `This device keeps the records of '${tenant}', not of '${this.#api.tenant}'.`);
    if (tenant === undefined) await this.#persistence.commit({ put: [['tenant', this.#api.tenant ?? null]] });
    for (const [key, value] of [...records].sort(([a], [b]) => (a < b ? -1 : 1))) {
      if (key.startsWith('cache:')) this.#cache.set(value.id, { ...value, moment: 0 });
      else if (key.startsWith('whole:')) this.#whole.set(key.slice('whole:'.length), value);
      else if (key.startsWith('queue:')) this.#queue.push({ ...value, direct: false });
      else if (key.startsWith('log:')) this.#log.push({ ...value, seq: Number(key.split(':')[1]) });
    }
    this.#seq = Math.max(0, ...records.filter(([key]) => /^(queue|log):/.test(key)).map(([key]) => Number(key.split(':')[1])));
    await this.#rebuild();
  }

  /** Every screen reads its lists again on a change, so while a queue is sent they are told once, at the end. */
  #moved(item) {
    this.#emit('queue', this.status);
    for (const id of item.writes) this.#changed.set(id, { id, type: this.#typeOf(item, id) });
  }

  #tellSent() {
    if (this.#changed.size === 0) return;
    const changed = [...this.#changed.values()];
    this.#changed.clear();
    this.#tellChange(changed);
  }

  #tell(item) {
    this.#emit('queue', this.status);
    if (item) this.#tellChange(item.writes.map((id) => ({ id, type: this.#typeOf(item, id) })));
    else this.#emit('change', { ids: [], types: this.#packages.types().map((type) => type.name) });
  }

  #tellChange(entries) {
    this.#emit('change', { ids: entries.map((entry) => entry.id), types: [...new Set(entries.map((entry) => entry.type).filter(Boolean))] });
  }

  #typeOf(item, id) {
    const made = JSON.parse(item.body).steps.find((step) => lower(step.id) === id && step.contentType);
    return this.#packages.type(made?.contentType ?? this.#cache.get(id)?.type)?.name;
  }

  #emit(event, detail) {
    for (const fn of this.#listeners[event]) {
      try {
        fn(detail);
      } catch (error) {
        console.error(error);
      }
    }
  }
}

/** An entry this person may write and not read has nothing to be read back. */
function unreadable(error) {
  if (error.status === 403) return undefined;
  throw error;
}

const pad = (seq) => String(seq).padStart(12, '0');
const queueRecord = ({ shown, note, busy, slow, ...item }) => [`queue:${pad(item.seq)}`, item];
const bare = ({ stale, moment, ...entry }) => ({ ...entry, data: plain(entry.data) });

/** The ids a batch writes, the ones it moves on, and every id it names. */
export function idsOf(steps) {
  const ids = (list) => [...new Set(list.map((step) => lower(step?.id)))];
  return {
    writes: ids(steps ?? []),
    moves: ids((steps ?? []).filter((step) => same(step?.op, 'transition'))),
    names: [...new Set((JSON.stringify(steps ?? []).match(UUID) ?? []).map(lower))],
  };
}

/** It uses an entry the earlier batch writes, or moves on an entry the earlier batch counts on. */
export const dependsOn = (item, earlier) => item.names.some((id) => earlier.writes.includes(id)) || item.moves.some((id) => earlier.names.includes(id));

const stepsOf = (item) => JSON.parse(item.body).steps.map((step, index) => ({ index, op: lower(step.op), id: lower(step.id), state: null }));
const queuedAnswer = (item) => ({ steps: stepsOf(item), queued: true });

const isAnsweredAlready = (error) => error.status === 409 && /Idempotency-Key.*already processed/i.test(error.message);
const isBusy = (error) => error.status === 409 && /(in progress|has not finished|Try again)/i.test(error.message);
/** What is written on a day has that day or a later one as its moment of writing. */
const WRITTEN_ON = new Set(['BusinessDate', 'At', 'PaidAt']);
const askedAs = (typeName, { where = {}, state }) => JSON.stringify([lower(typeName), where, state === undefined ? null : lower(state)]);
const isPassing = (error) => error.offline || error.status >= 500 || error.status === 408 || error.status === 429;
const isTooSlow = (error) => error.status >= 500 || error.cause?.name === 'TimeoutError';
const isRefused = (item) => Boolean(item.refused);
const isUnanswered = (item) => item.tries > 0 && !item.refused;
const isRefusal = (error) => !isPassing(error) && !isBusy(error) && error.status !== 401;
