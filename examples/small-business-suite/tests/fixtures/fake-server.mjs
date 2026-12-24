// The parts of the API the client uses, answered by a LocalStore, with a wire that can be cut.
//
//   const server = new FakeServer(packageDocument, options)
//   server.fetch                       give this to ApiStore
//   server.cut = 'before' | 'after'    lose the next batch before it arrives, or lose its answer after it is kept
//   server.down = true                 nothing gets through
//   server.stall = { kept, until }     answer the next batch with a timeout, having kept it or not, and say until that time that its key is in
//                                      progress. After it the server has forgotten the key, as barakoCMS does after ten minutes
//   server.now = () => time            the clock for that
//   server.fail = (method, path) => bool   answer these with a 503
//   server.posted                      how many batches changed something

import { meets } from '../../web/engine/filters.mjs';
import { LocalStore, MemoryPersistence, StoreError } from '../../web/engine/local-store.mjs';

const reply = (status, body, headers = {}) => new Response(body === null ? null : JSON.stringify(body), { status, headers });

export class FakeServer {
  constructor(packageDocument, { users, ...options }) {
    this.users = users;
    this.store = new LocalStore(packageDocument, { persistence: new MemoryPersistence(), user: users[0], ...options });
    this.down = false;
    this.cut = null;
    this.stall = null;
    this.stalled = new Map();
    this.fail = () => false;
    this.now = Date.now;
    this.expired = new Set();
    this.posted = 0;
    this.requests = [];
    this.bodies = [];
    this.fetch = (url, options) => this.#answer(new URL(url), options);
  }

  async #answer(url, { method, body, headers }) {
    if (this.down) throw new TypeError('fetch failed');
    this.requests.push(`${method} ${url.pathname}`);
    if (this.fail(method, url.pathname)) return new Response('Service Unavailable', { status: 503 });
    const batch = url.pathname === '/api/contents/batch';
    if (batch && this.cut === 'before') return this.#cutNow();
    if (batch && this.stall) return this.#stallNow(method, url, body, headers);
    if (batch && this.stalled.get(headers['Idempotency-Key']) > this.now()) return new Response('A request with this Idempotency-Key is still in progress.', { status: 409 });
    const response = await this.#route(method, url, body, headers);
    return batch && this.cut === 'after' ? this.#cutNow() : response;
  }

  #cutNow() {
    this.cut = null;
    throw new TypeError('fetch failed');
  }

  async #stallNow(method, url, body, headers) {
    const { kept, until } = this.stall;
    this.stall = null;
    this.stalled.set(headers['Idempotency-Key'], until);
    if (kept) await this.#route(method, url, body, { ...headers, 'Idempotency-Key': crypto.randomUUID() });
    throw new DOMException('The operation was aborted due to timeout', 'TimeoutError');
  }

  async #route(method, url, body, headers) {
    if (url.pathname === '/api/auth/login') return this.#login(JSON.parse(body));
    if (url.pathname === '/api/auth/refresh') return this.#login({ username: JSON.parse(body).refreshToken.split(':')[1] });
    const token = headers.authorization?.split(' ')[1];
    const user = this.users.find((candidate) => token?.startsWith(`${candidate.name}.`));
    if (!user || this.expired.has(token)) return reply(401, null);
    try {
      return await this.#signedIn(method, url, body, headers, user);
    } catch (error) {
      if (!(error instanceof StoreError)) throw error;
      if (error.status === 422 && /Idempotency-Key/.test(error.message)) return new Response(error.message, { status: 422 });
      return reply(error.status, { errors: [{ name: error.step === null ? 'generalErrors' : `steps[${error.step}]`, reason: error.message }] });
    }
  }

  #login({ username }) {
    this.logins = (this.logins ?? 0) + 1;
    const user = this.users.find((candidate) => candidate.name === username);
    return user ? reply(200, { token: `${user.name}.${this.logins}`, refreshToken: `refresh:${user.name}`, expiry: null }) : reply(401, null);
  }

  async #signedIn(method, url, body, headers, user) {
    const { store } = this;
    if (url.pathname === '/api/me') return reply(200, { userId: user.id, username: user.name, displayName: user.name, tenant: headers['X-Tenant'] ?? 'default', roles: user.roles.map((name) => ({ name })) });
    store.user = user;
    if (url.pathname === '/api/contents/batch') {
      this.bodies.push([headers['Idempotency-Key'], body]);
      const { replayed, ...answer } = await store.batch(JSON.parse(body).steps, { key: headers['Idempotency-Key'] });
      if (!replayed) this.posted++;
      return reply(200, { ...answer, dryRun: false }, replayed ? { 'Idempotent-Replayed': 'true' } : {});
    }
    if (url.pathname === '/api/contents') return this.#list(url.searchParams);
    const id = url.pathname.split('/').at(-1);
    if (method === 'PUT') {
      const { data, version } = JSON.parse(body);
      return reply(200, { id, version: (await store.update(id, data, { version })).version });
    }
    const entry = await store.get(id);
    return entry ? reply(200, wire(entry)) : reply(404, null);
  }

  async #list(query) {
    const type = query.get('contentType');
    const known = await this.store.list(type);
    const asked = [...query].flatMap(([name, text]) => {
      const [, field, op] = /^filter\[(.+)\]\[(\w+)\]$/.exec(name) ?? [];
      const isNumber = known.some((entry) => typeof entry.data[field] === 'number');
      return field ? [(data) => (op === 'eq' ? String(data[field]) === text : meets(data, [{ name: field, op, value: isNumber ? Number(text) : text }]))] : [];
    });
    const all = known.filter((entry) => asked.every((fits) => fits(entry.data)));
    const [page, size] = [Number(query.get('page')), Number(query.get('pageSize'))];
    return reply(200, { items: all.slice((page - 1) * size, page * size).map(wire), page, pageSize: size, totalItems: all.length });
  }
}

const wire = ({ type, state, createdBy, ...entry }) => ({ ...entry, contentType: type.toLowerCase(), lifecycleState: state, lastModifiedByName: null });
