// Raw requests by the people of a small business, each with their own role, to see what gets past the screens and the commands.
// They go to a LocalStore, and to a running barakoCMS when one is named:
//   SUITE_SERVER=http://127.0.0.1:5005 SUITE_PASSWORDS=<file of tools/setup-business.mjs> node --test tests/books-access.test.mjs tests/construction-access.test.mjs
// Run one file after the other (--test-concurrency=1): the books close the last month for a moment, and need every shift closed.
// The server needs the full package, set up with --kind full and the staff list of WHO below. It is written to, so use one made for trying.
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
import { buildPackages, readParts } from '../tools/build-package.mjs';
import { PasswordFile, STAFF_DOMAIN } from '../tools/setup-business.mjs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { inBooks, taxSettings } from './books-helper.mjs';
import { ACCOUNTS } from '../web/parts/books/chart.mjs';

const { files } = buildPackages(readParts(fileURLToPath(new URL('../package/parts', import.meta.url))));
const packageDocument = JSON.parse(files['full.json']);
const selfTransitions = JSON.parse(files['self-transitions.json']);

/** The sign-in name of each role on the server. */
export const WHO = { Owner: 'olga', Supervisor: 'sergio', 'Front desk': 'fe', Cashier: 'carlo', Bookkeeper: 'berto', 'Site engineer': 'sita' };
const { SUITE_SERVER, SUITE_PASSWORDS } = process.env;
export const isLive = Boolean(SUITE_SERVER && SUITE_PASSWORDS);

export const id = () => crypto.randomUUID();
export const make = (contentType, data, entry = id()) => ({ op: 'create', contentType, id: entry, data });
export const move = (entry, transition, data = {}) => ({ op: 'transition', id: entry, transition, data });
export const dated = (date) => ({ BusinessDate: date, Period: date.slice(0, 7) });
export const manilaToday = () => new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);

/** A day of its own, long ago, so that the checks can be run again on the same server. */
export const oldDay = () => `${1900 + Math.floor(Math.random() * 100)}-${String(1 + Math.floor(Math.random() * 12)).padStart(2, '0')}-${String(1 + Math.floor(Math.random() * 28)).padStart(2, '0')}`;

/** { staff: { role: id }, send(role, steps) } where send answers { status, text }. */
export async function openBusiness() {
  return isLive ? new Live().open() : new Local().open();
}

class Business {
  staff = {};

  async allowed(role, ...steps) {
    const { status, text } = await this.send(role, inBooks(steps));
    assert.equal(status, 200, `${role} should be allowed: ${text}`);
    return steps.at(-1).id;
  }

  /** Refused by a permission or a rule, not because the request itself was malformed. */
  async refused(role, steps, message) {
    const { status, text } = await this.send(role, inBooks([steps].flat()));
    assert.ok([403, 409, 422].includes(status), `${role} should be refused, and the answer was ${status} ${text}`);
    if (message && status !== 403) assert.match(text, message);
    return status;
  }
}

class Local extends Business {
  now = () => new Date();

  async open() {
    this.people = Object.fromEntries(Object.keys(WHO).map((role) => [role, { id: id(), name: `The ${role}`, roles: [role] }]));
    this.store = new LocalStore(packageDocument, { user: this.people.Owner, selfTransitions, timeZone: 'Asia/Manila', clock: () => this.now() });
    const steps = Object.entries(this.people).map(([role, user]) => make('staff', { Name: user.name, Position: role, UserId: user.id }, (this.staff[role] = id())));
    await this.allowed('Owner', ...steps, ...ACCOUNTS.map((account) => make('account', { ...account })), ...taxSettings([{ from: '2020-01-01' }]));
    return this;
  }

  storeOf(role) {
    this.store.user = this.people[role];
    return this.store;
  }

  async send(role, steps) {
    this.storeOf(role);
    return this.store.batch(steps, { key: id() }).then(() => ({ status: 200, text: '' }), (error) => ({ status: error.status, text: error.message }));
  }
}

class Live extends Business {
  tokens = {};
  passwords = new PasswordFile(SUITE_PASSWORDS);

  /** For what has to be there before the raw requests: a client signed in as this person. */
  async storeOf(role) {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
    await store.login(`${WHO[role]}@${STAFF_DOMAIN}`, this.passwords.for(WHO[role]));
    return store;
  }

  async open() {
    for (const [role, name] of Object.entries(WHO)) {
      const { status, body } = await this.#call('POST', '/api/auth/login', { username: `${name}@${STAFF_DOMAIN}`, password: this.passwords.for(name) });
      assert.equal(status, 200, `${name} cannot sign in`);
      this.tokens[role] = body.token;
    }
    const { body } = await this.#call('GET', '/api/contents?contentType=staff&pageSize=100', undefined, 'Owner');
    for (const row of body.items) this.staff[row.data.Position] = row.id;
    assert.ok(Object.keys(WHO).every((role) => this.staff[role]), 'The staff list of the server does not hold every role');
    return this;
  }

  async send(role, steps) {
    const { status, body } = await this.#call('POST', '/api/contents/batch', { steps }, role, { 'Idempotency-Key': id() });
    return { status, text: status === 200 ? '' : JSON.stringify(body.errors ?? body) };
  }

  async #call(method, path, body, role, headers = {}) {
    const response = await fetch(SUITE_SERVER + path, {
      method, body: body && JSON.stringify(body), headers: { 'content-type': 'application/json', ...(role && { authorization: `Bearer ${this.tokens[role]}` }), ...headers },
    });
    return { status: response.status, body: await response.json().catch(() => ({})) };
  }
}
