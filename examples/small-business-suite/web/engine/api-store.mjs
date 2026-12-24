// The same store over HTTP. The server decides everything; this only asks, pages and turns refusals into StoreError.
//
//   const store = new ApiStore({ baseUrl, packageDocument, fetch, tenant, timeoutMs, onSession });
//   await store.login(username, password)     -> { requiresMfa } when a second step is needed, else { user }
//   store.resume(session)                     picks up a session kept by the page, without asking the server
//   onSession(session)                        is called when the session changes, so the page can keep it; null when it ended
//   await store.switchTenant(slug)
//
// An entry's createdBy is known only while nobody has changed the entry: the API answers with who changed it last.

import { asJson, NO_REASON, PackageView, plain, lower, same, StoreError } from './package.mjs';
import { refuseAppendOnly, withTotals } from './local-store.mjs';

export { StoreError } from './package.mjs';

const PAGE = 100;
const LIST_CAP = 10_000;
const MAX_FILTERS = 5;
const FORBIDDEN = 'Forbidden.';

export class ApiStore {
  #baseUrl;
  #fetch;
  #view;
  #timeoutMs;
  #onSession;
  #refreshing = null;
  #listeners = new Set();

  constructor({ baseUrl = '', packageDocument, fetch = globalThis.fetch, tenant = null, timeoutMs = 30_000, onSession = () => {} }) {
    this.#baseUrl = baseUrl.replace(/\/$/, '');
    this.#fetch = (...args) => fetch(...args);
    this.#view = packageDocument instanceof PackageView ? packageDocument : new PackageView(packageDocument);
    this.#timeoutMs = timeoutMs;
    this.#onSession = onSession;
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
    const { answer, replayed } = await this.#request('POST', '/api/contents/batch', { text: body, headers: key ? { 'Idempotency-Key': key } : {} });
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

  async list(typeName, { where = {}, state, limit = LIST_CAP } = {}) {
    const type = this.#knownType(typeName);
    const wanted = Object.entries(where).map(([name, value]) => [declared(type, name), value]);
    const query = wanted.slice(0, MAX_FILTERS).map(([name, value]) => [`filter[${name}][eq]`, String(value)]);
    const local = wanted.slice(MAX_FILTERS);
    const matches = (entry) => (state === undefined || same(entry.state, state)) && local.every(([name, value]) => entry.data[name] === value);

    const found = new Map();
    let total = Infinity;
    let read = 0;
    for (let page = 1; read < total && read < Math.max(limit, LIST_CAP) && found.size < limit; page++) {
      const answer = await this.#call('GET', `/api/contents?${new URLSearchParams([['contentType', type.name], ['page', page], ['pageSize', PAGE], ...query])}`);
      total = answer.totalItems;
      read += answer.items.length;
      if (answer.items.length === 0) break;
      for (const item of answer.items) if (matches({ state: item.lifecycleState, data: item.data })) found.set(item.id, this.#entry(item));
    }
    const entries = [...found.values()].slice(0, limit);
    const complete = read >= total && found.size <= limit;
    return withTotals(entries, complete ? found.size : Math.max(total, entries.length + 1));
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

  async #attempt(method, path, { text, headers = {} }) {
    let response;
    let body;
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
    } catch (cause) {
      throw new StoreError(0, 'The server could not be reached.', { offline: true, cause });
    }
    if (!response.ok) throw refusal(response, body);
    return { answer: parsed(body), replayed: lower(response.headers.get('Idempotent-Replayed')) === 'true' };
  }
}

const sessionOf = ({ token, refreshToken = null, expiry = null }) => ({ token, refreshToken, expiry });

const STATUS_NAMES = ['Draft', 'Published', 'Archived'];
const statusName = (status) => (typeof status === 'number' ? STATUS_NAMES[status] : status);

function declared(type, name) {
  const field = type.byName.get(lower(name));
  if (!field) throw new StoreError(400, `'${type.name}' does not declare '${name}'.`);
  return field.name;
}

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
  const errors = parsed(text)?.errors;
  const list = Array.isArray(errors) ? errors : [];
  const step = /^steps\[(\d+)\]/i.exec(list[0]?.name ?? '');
  const message = list.map((error) => error.reason).filter(Boolean).join(' ')
    || (list.length > 0 && NO_REASON) || parsed(text)?.detail || parsed(text)?.title || (parsed(text) === null && text.trim()) || defaultMessage(response.status);
  return new StoreError(response.status, message, { step: step ? Number(step[1]) : null });
}

function defaultMessage(status) {
  if (status === 401) return 'Please sign in again.';
  if (status === 403) return FORBIDDEN;
  if (status === 404) return 'Entry not found.';
  return `The server answered ${status}.`;
}
