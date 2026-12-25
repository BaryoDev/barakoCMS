import { LocalStore, MemoryPersistence, IndexedDbPersistence } from '../engine/local-store.mjs';
import { packageDocument, selfTransitions } from '../package/suite.mjs';
import { session, newId } from './session.mjs';
import { storage } from './storage.mjs';
import { registry } from './registry.mjs';
import { today } from './dates.mjs';

export const TIME_ZONE = 'Asia/Manila';
const NAMES = ['Liza Santos', 'Mark Rivera', 'Joy Castro', 'Nena Flores', 'Tess Villar', 'Rico Salazar', 'Dan Ocampo', 'Mila Ferrer'];
const FIRST = ['Owner', 'Supervisor', 'Front desk', 'Cashier', 'Housekeeping', 'Bookkeeper'];

/** The address of the server, or null for the practice copy. */
export const serverOf = (config) => (typeof config?.baseUrl === 'string' && config.baseUrl.trim() ? new URL(config.baseUrl.trim(), location.href).href.replace(/\/$/, '') : null);

export async function connect(config) {
  const server = serverOf(config);
  if (server === null) return connectDemo();
  const { connectServer } = await import('./connect-server.mjs');
  return connectServer(server, config, { packageDocument, selfTransitions });
}

/** One made-up person for each role in the package. */
export function demoUsers(roles = Object.keys(packageDocument.roles ?? {})) {
  const order = [...FIRST.filter((r) => roles.includes(r)), ...roles.filter((r) => !FIRST.includes(r))];
  return order.map((role, i) => ({ id: `00000000-0000-4000-8000-${String(i + 1).padStart(12, '0')}`, name: NAMES[i % NAMES.length], role, roles: [role] }));
}

export async function canKeep() {
  try {
    await new Promise((resolve, reject) => {
      const request = indexedDB.open('suite-probe', 1);
      request.onsuccess = () => { request.result.close(); indexedDB.deleteDatabase('suite-probe'); resolve(); };
      request.onerror = () => reject(request.error);
      request.onblocked = () => reject(new Error('blocked'));
    });
    return true;
  } catch {
    return false;
  }
}

/** The sample businesses are in web/demo; without them there is one empty practice business. */
async function readDemo() {
  try {
    return await import('../demo/index.mjs');
  } catch (error) {
    console.warn('No sample businesses:', error.message);
    return { businesses: [{ id: 'practice', name: 'Practice business' }] };
  }
}

/** What a kind of business has on its menu when nothing else says so. Any other kind has everything. */
const PARTS_OF = { Hotel: ['hotel', 'pos', 'inventory', 'books'], Shop: ['pos', 'inventory', 'books'], Construction: ['construction', 'inventory', 'books'] };

/** Follows the store's own record of the business, so a changed name or address shows at once. */
let stopFollowing = () => {};
export function followBusiness(store, tenant) {
  stopFollowing();
  const read = async () => {
    const [entry] = await store.list('business', { limit: 1 });
    const { Name, Address, Phone, PrintFooter, Kind } = entry?.data ?? {};
    session.update({ tenant: { ...tenant, name: Name ?? tenant.name, address: Address ?? tenant.address, phone: Phone, footer: PrintFooter, parts: tenant.parts ?? PARTS_OF[Kind] }, settings: entry?.data ?? {} });
  };
  const quietly = () => read().catch((error) => console.warn(error.message));
  stopFollowing = store.on('change', ({ types } = {}) => { if (!types || types.length === 0 || types.includes('business')) quietly(); });
  return quietly();
}

/** Builds the sample in memory and puts it in the store in one go: thousands of small writes would keep a tablet busy for minutes. */
async function seed(store, business, user, options) {
  const draft = new LocalStore(packageDocument, { user, selfTransitions, timeZone: TIME_ZONE });
  const start = (await business.seed(draft, { users: options.users, newId, today: today() })) ?? {};
  await store.importAll(await draft.exportAll());
  return start;
}

/** The practice people carry the names the sample business has on its staff list. */
export async function namedFromStaff(store, users) {
  const staff = await store.list('staff').catch(() => []);
  return users.map((user) => ({ ...user, name: staff.find(({ data }) => data.UserId === user.id)?.data.Name ?? user.name }));
}

async function connectDemo() {
  const [{ businesses: offered, users = demoUsers() }, lasting] = await Promise.all([readDemo(), canKeep()]);
  const installed = offered.filter((b) => !b.parts || registry.parts().some((part) => part.id === b.parts[0]));
  const businesses = installed.length > 0 ? installed : offered;
  const open = new Map();
  const notes = [];
  let store = null;

  async function openBusiness(business) {
    if (open.has(business.id)) return open.get(business.id);
    const persistence = lasting ? new IndexedDbPersistence(`suite-${business.id}`) : new MemoryPersistence();
    const made = new LocalStore(packageDocument, { persistence, user: users[0], selfTransitions, timeZone: TIME_ZONE });
    const empty = (await made.list('business', { limit: 1 })).length === 0;
    if (empty && business.seed) await fill(made, business);
    open.set(business.id, made);
    return made;
  }
  async function fill(target, business) {
    try {
      await seed(target, business, users[0], { users });
    } catch (error) {
      console.error(error);
      notes.push({ title: `The sample entries for ${business.name} could not be made`, body: `It opens empty. ${error.message}` });
    }
  }
  const workAs = (user) => {
    store.user = user;
    session.update({ user, shift: null, businessDate: null });
  };

  const connection = {
    store: null, users, businesses, notes,
    pickUser: (id) => {
      const user = connection.users.find((u) => u.id === id) ?? connection.users[0];
      storage.set('demo-user', user.id);
      workAs(user);
    },
    pickBusiness: async (id) => {
      const business = businesses.find((b) => b.id === id) ?? businesses[0];
      connection.store = store = await openBusiness(business);
      storage.set('demo-business', business.id);
      const tenant = { id: business.id, name: business.name, place: business.place, address: business.address, parts: business.parts };
      session.update({ tenant, settings: {} });
      connection.users = await namedFromStaff(store, users);
      workAs(connection.users.find((u) => u.id === session.get().user.id) ?? connection.users[0]);
      await followBusiness(store, tenant);
    },
    status: () => ({ mode: 'demo', online: true, waiting: 0, refused: 0, lasting }),
    onStatus: () => () => {},
    signedIn: () => true,
    onSignedOut: () => {},
    /** Puts the practice business back as it was on the first day. */
    startOver: async () => {
      await store.reset();
      await fill(store, businesses.find((b) => b.id === session.get().tenant.id));
      workAs(session.get().user);
    },
  };
  await connection.pickBusiness(storage.get('demo-business'));
  connection.pickUser(storage.get('demo-user'));
  return connection;
}
