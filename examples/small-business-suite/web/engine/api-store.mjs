// The same store over HTTP. The server decides everything; this only asks, pages and turns refusals into StoreError.
//
//   const store = new ApiStore({ baseUrl, packageDocument, fetch, tenant, timeoutMs, onSession, onClock, listCap });
//   await store.login(username, password)     -> { requiresMfa } when a second step is needed, else { user }
//   store.resume(session)                     picks up a session kept by the page, without asking the server
//   onSession(session)                        is called when the session changes, so the page can keep it; null when it ended
//   await store.switchTenant(slug)
//   store.clockAhead                          milliseconds this device is ahead of the server, null while it is not known;
//                                             onClock(ms) is called when that changes
//
// An entry's createdBy is known only while nobody has changed the entry: the API answers with who changed it last.

import { asJson, CutOff, NO_REASON, PackageView, plain, lower, same, StoreError } from './package.mjs';
import { conditionsOf, meets } from './filters.mjs';
import { dropLeftTurns } from './left-turns.mjs';
import { neverCut, refuseAppendOnly, withTotals } from './local-store.mjs';

export { CutOff, StoreError } from './package.mjs';

const PAGE = 100;
const LIST_CAP = 10_000;
const MAX_FILTERS = 5;
/** One device never asks for more at a time, whatever a page or a payment needs: every request holds a connection of the server to its database. */
const AT_ONCE = 6;
// An answer that took longer says little about the time, and the server gives whole seconds only.
const SLOW_MS = 20_000;
const CLOCK_NEWS_MS = 30_000;
const FORBIDDEN = 'Forbidden.';

export class ApiStore {
  #baseUrl;
  #fetch;
  #view;
  #timeoutMs;
  #onSession;
  #onClock;
  #listCap;
  #refreshing = null;
  #listeners = new Set();
  #notThere = new Set();
  #going = 0;
  #waiting = [];

  constructor({ baseUrl = '', packageDocument, fetch = globalThis.fetch, tenant = null, timeoutMs = 30_000, onSession = () => {}, onClock = () => {}, listCap = LIST_CAP }) {
    this.#baseUrl = baseUrl.replace(/\/$/, '');
    this.#fetch = (...args) => fetch(...args);
    this.#view = packageDocument instanceof PackageView ? packageDocument : new PackageView(packageDocument);
    this.#timeoutMs = timeoutMs;
    this.#onSession = onSession;
    this.#onClock = onClock;
    this.#listCap = listCap;
    this.clockAhead = null;
    this.tenant = tenant;
    this.user = null;
    this.session = null;
  }

  // Session

  async login(username, password) {
    const answer = await this.#call('POST', '/api/auth/login', { body: { username, password } });
    if (!answer.token) return { requiresMfa: answer.requiresMfa === true, requiresDeviceApproval: answer.requiresDeviceApproval === true, message: answer.message ?? null };
    await this.#begin(answer);
    return { user: this.user };
  }

  resume(session) {
    this.session = session;
    this.user = session.user;
    this.tenant = session.tenant;
  }

  async #begin(tokens) {
    this.session = sessionOf(tokens);
    const me = await this.#call('GET', '/api/me');
    this.user = { id: me.userId, name: me.displayName || me.username, username: me.username, roles: (me.roles ?? []).map((role) => role.name ?? role) };
    this.tenant = me.tenant ?? this.tenant;
    this.#keep(tokens);
  }

  #keep(tokens) {
    this.session = { ...sessionOf(tokens), user: this.user, tenant: this.tenant };
    this.#onSession(this.session);
  }

  /** A refresh token works once, so requests that find the session expired together share one refresh. */
  #refresh() {
    this.#refreshing ??= this.#attempt('POST', '/api/auth/refresh', { text: JSON.stringify({ refreshToken: this.session.refreshToken }) })
      .then(({ answer }) => this.#keep(answer))
      .finally(() => { this.#refreshing = null; });
    return this.#refreshing;
  }

  async switchTenant(tenant) {
    const answer = await this.#call('POST', '/api/me/switch', { body: { tenant } });
    this.tenant = tenant;
    await this.#begin(answer);
  }

  logout() {
    this.session = null;
    this.user = null;
    this.#onSession(null);
  }

  // Store

  async batch(steps, { key } = {}) {
    const answer = await this.send(JSON.stringify({ steps }), key);
    this.tell(steps.map((step) => step.id), steps.map((step) => step.contentType).filter(Boolean));
    return answer;
  }

  /** Posts a batch exactly as written: the server compares a repeated key by the bytes of the body. */
  async send(body, key) {
    const post = (tries) => this.#request('POST', '/api/contents/batch', { text: body, headers: key ? { 'Idempotency-Key': key } : {} }).catch(async (error) => {
      if (tries > 1 && await dropLeftTurns(this, JSON.parse(body).steps, error)) return post(tries - 1);
      throw error;
    });
    // A turn may be left on the bill and another on the drawer.
    const { answer, replayed } = await post(3);
    const taken = answer.steps.map(({ index, op, id, state }) => ({ index, op, id, state }));
    return replayed ? { steps: taken, replayed: true } : { steps: taken };
  }

  /** Resolves when the server answers anything at all, and throws the offline StoreError when it does not. */
  async probe() {
    try {
      await this.#attempt('GET', '/health', {});
    } catch (error) {
      if (error.offline) throw error;
    }
  }

  async update(id, data, { version } = {}) {
    const stored = await this.get(id);
    if (!stored) throw new StoreError(404, 'Entry not found.');
    refuseAppendOnly(this.#view, stored.type);
    await this.#call('PUT', `/api/contents/${id}`, { body: { data: asJson(data), ...(version && { version }) } });
    this.tell([lower(id)], [stored.type]);
    return this.get(id);
  }

  /** Newest first, or oldest first. With a `limit` the answer may be cut off, and says so in `capped`; without one a list that is too long is refused.
   *  The server may run a smaller package than this program carries. A type it does not have holds nothing, and has no field to filter by. */
  async list(typeName, options = {}) {
    const isEmpty = async () => (await this.#listed(typeName, { limit: 1 })).length === 0;
    const hasConditions = Object.keys(options.where ?? {}).length > 0;
    if (hasConditions && this.#notThere.has(typeName)) {
      if (await isEmpty()) return withTotals([], 0);
      this.#notThere.delete(typeName);
    }
    try {
      const found = await this.#listed(typeName, options);
      if (found.total === 0 && !hasConditions && options.state === undefined) this.#notThere.add(typeName);
      return found;
    } catch (error) {
      if (error.status !== 400 || !hasConditions || !await isEmpty()) throw error;
      this.#notThere.add(typeName);
      return withTotals([], 0);
    }
  }

  async #listed(typeName, { where = {}, state, limit: asked, oldest = false, upTo = 0 } = {}) {
    const cap = Math.max(this.#listCap, upTo);
    const limit = asked ?? cap;
    const type = this.#knownType(typeName);
    const wanted = conditionsOf(type, where);
    const sent = wanted.filter(({ value }) => value !== null).slice(0, MAX_FILTERS);
    // An equal value is the server's to decide. The others are looked at again, because the server also finds entries that hold an explicit null.
    const here = wanted.filter((condition) => !sent.includes(condition) || condition.op !== 'is');
    const matches = (entry) => (state === undefined || same(entry.state, state)) && meets(entry.data, here);
    const size = state === undefined && here.length === 0 ? Math.min(PAGE, limit) : PAGE;
    const query = [['contentType', type.name], ['pageSize', size], ...(oldest ? [['sortOrder', 'asc']] : []), ...sent.map(({ name, op, value }) => [`filter[${name}][${op === 'is' ? 'eq' : op}]`, String(value)])];
    const pageOf = (page) => this.#call('GET', `/api/contents?${new URLSearchParams([...query, ['page', page]])}`);

    const found = new Map();
    let total = Infinity;
    let read = 0;
    const most = Math.max(limit, cap);
    for (let next = 1; read < total && read < most && found.size < limit;) {
      // The first page says how many there are, and the rest is asked for side by side.
      const left = next === 1 ? 1 : Math.min(AT_ONCE, Math.ceil((Math.min(total, most) - read) / size));
      const answers = await Promise.all(Array.from({ length: left }, (_, i) => pageOf(next + i)));
      next += left;
      const items = answers.flatMap((answer) => answer.items);
      total = answers.at(-1).totalItems;
      read += items.length;
      if (items.length === 0) break;
      // Nobody asked for a part of it and it cannot be read whole, so the rest need not be asked for.
      if (asked === undefined && total > most) throw new CutOff();
      for (const item of items) if (matches({ state: item.lifecycleState, data: item.data })) found.set(item.id, this.#entry(item));
    }
    const entries = [...found.values()].slice(0, limit);
    const complete = read >= total && found.size <= limit;
    return neverCut(withTotals(entries, complete ? found.size : Math.max(total, entries.length + 1)), asked);
  }

  async get(id) {
    try {
      return this.#entry(await this.#call('GET', `/api/contents/${encodeURIComponent(id)}`));
    } catch (error) {
      if (error instanceof StoreError && error.status === 404) return null;
      throw error;
    }
  }

  preview(typeName, data) {
    return plain(this.#view.compute(this.#knownType(typeName), asJson(data)));
  }

  definition(typeName) {
    return this.#view.type(typeName)?.definition;
  }

  /** What the package's rules say. The server's answer is the one that counts. */
  can(action, typeName, transition) {
    if (action === 'update' && !this.#view.editable(typeName)) return false;
    return this.#view.type(typeName) !== undefined && this.#view.allows(this.user, action, typeName, { transition });
  }

  on(event, fn) {
    if (event !== 'change') throw new TypeError(`A store has no event '${event}'.`);
    this.#listeners.add(fn);
    return () => this.#listeners.delete(fn);
  }

  tell(ids, types) {
    for (const fn of this.#listeners) {
      try {
        fn({ ids, types: [...new Set(types)] });
      } catch (error) {
        console.error(error);
      }
    }
  }

  // HTTP

  #entry({ id, contentType, data, lifecycleState, status, createdAt, updatedAt, lastModifiedBy, lastModifiedByName, version }) {
    const type = this.#view.type(contentType);
    return {
      id, type: type?.name ?? contentType, data, state: lifecycleState ?? type?.lifecycle?.initialState ?? null, status: statusName(status), createdAt,
      createdBy: version === 1 ? lastModifiedBy : null, updatedAt, lastModifiedBy, lastModifiedByName: lastModifiedByName ?? null, version,
    };
  }

  #knownType(name) {
    const type = this.#view.type(name);
    if (!type) throw new StoreError(400, `'${name}' is not a content type of this package.`);
    return type;
  }

  async #call(method, path, { body } = {}) {
    return (await this.#request(method, path, { text: body === undefined ? undefined : JSON.stringify(body) })).answer;
  }

  async #request(method, path, options) {
    const { session } = this;
    try {
      return await this.#attempt(method, path, options);
    } catch (error) {
      if (error.status !== 401 || !session?.refreshToken) throw error;
      if (this.session === session) await this.#refresh();
      return this.#attempt(method, path, options);
    }
  }

  /** Two clocks that differ put an entry on the wrong day, and only an answer of the server can tell. */
  #compareClocks(date, began) {
    const server = Date.parse(date ?? '');
    const now = Date.now();
    if (Number.isNaN(server) || now - began > SLOW_MS) return;
    const before = this.clockAhead;
    this.clockAhead = Math.round((began + now) / 2 - server);
    if (before === null || Math.abs(this.clockAhead - before) > CLOCK_NEWS_MS) this.#onClock(this.clockAhead);
  }

  /** Waits for a place. A save, a sign-in and the look whether the server is there go before what is only read. */
  #place(isUrgent) {
    return new Promise((go, stop) => {
      const at = isUrgent ? this.#waiting.findLastIndex((one) => one.isUrgent) + 1 : this.#waiting.length;
      this.#waiting.splice(at, 0, { go, stop, isUrgent });
    });
  }

  /** Whoever is next takes the place at once, so nobody else comes in between. */
  #leave() {
    const next = this.#waiting.shift();
    if (next) next.go();
    else this.#going -= 1;
  }

  /** A server that did not answer one question in all that time is not asked the others one after another, which would take many times as long. */
  #stopReading(error) {
    const reads = this.#waiting.filter((one) => !one.isUrgent);
    this.#waiting = this.#waiting.filter((one) => one.isUrgent);
    for (const one of reads) one.stop(error);
  }

  async #attempt(method, path, options) {
    if (this.#going < AT_ONCE) this.#going += 1;
    else await this.#place(method !== 'GET' || path === '/health');
    try {
      return await this.#ask(method, path, options);
    } finally {
      this.#leave();
    }
  }

  async #ask(method, path, { text, headers = {} }) {
    let response;
    let body;
    const began = Date.now();
    try {
      response = await this.#fetch(this.#baseUrl + path, {
        method, body: text, signal: AbortSignal.timeout(this.#timeoutMs), headers: {
          accept: 'application/json', ...headers,
          ...(text !== undefined && { 'content-type': 'application/json' }),
          ...(this.session && { authorization: `Bearer ${this.session.token}` }),
          ...(this.tenant && { 'X-Tenant': this.tenant }),
        },
      });
      body = await response.text();
      this.#compareClocks(response.headers.get('date'), began);
    } catch (cause) {
      const error = new StoreError(0, 'The server could not be reached.', { offline: true, cause });
      if (cause?.name === 'TimeoutError') this.#stopReading(error);
      throw error;
    }
    if (!response.ok) throw refusal(response, body);
    return { answer: parsed(body), replayed: lower(response.headers.get('Idempotent-Replayed')) === 'true' };
  }
}

const sessionOf = ({ token, refreshToken = null, expiry = null }) => ({ token, refreshToken, expiry });

const STATUS_NAMES = ['Draft', 'Published', 'Archived'];
const statusName = (status) => (typeof status === 'number' ? STATUS_NAMES[status] : status);

function parsed(text) {
  if (text === '') return null;
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

/** Problem details, or the plain text the idempotency check answers with. */
function refusal(response, text) {
  // What a server says about its own trouble is for its log. Nothing it says tells whether the entry was kept.
  if (response.status >= 500) return new StoreError(response.status, TOO_SLOW, { cause: text.slice(0, 500) });
  const errors = parsed(text)?.errors;
  const list = Array.isArray(errors) ? errors : [];
  const step = /^steps\[(\d+)\]/i.exec(list[0]?.name ?? '');
  const message = list.map((error) => error.reason).filter(Boolean).join(' ')
    || (list.length > 0 && NO_REASON) || parsed(text)?.detail || parsed(text)?.title || (parsed(text) === null && text.trim()) || defaultMessage(response.status);
  return new StoreError(response.status, message, { step: step ? Number(step[1]) : null });
}

const TOO_SLOW = 'The server is too slow or has a problem. What you were saving is not saved yet. Try again with the same button: it is not saved twice.';

function defaultMessage(status) {
  if (status === 401) return 'Please sign in again.';
  if (status === 403) return FORBIDDEN;
  if (status === 404) return 'Entry not found.';
  return `The server did not take this (${status}).`;
}
