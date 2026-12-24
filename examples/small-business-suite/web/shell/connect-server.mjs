import { ApiStore } from '../engine/api-store.mjs';
import { OfflineStore } from '../engine/offline-store.mjs';
import { IndexedDbPersistence, MemoryPersistence, StoreError } from '../engine/local-store.mjs';
import { followBusiness, canKeep, TIME_ZONE } from './connect.mjs';
import { session } from './session.mjs';
import { storage } from './storage.mjs';
import { toasts } from './notices.mjs';

const SAVED = 'server-session';
const TAKE_ALONG = 1000;
// A send that takes less than this is not worth a word: the status would flicker at every save.
const QUIET_MS = 1500;

const titleOf = (store, steps) => {
  const made = steps.find((step) => step.op === 'create');
  const name = made ? store.definition(made.contentType)?.displayName ?? made.contentType : 'Change of status';
  return steps.length > 1 ? `${name}, with ${steps.length - 1} more` : name;
};

/** The shell's view of an OfflineStore: status in the words the status line uses, and what a person can do about it. */
export function watchQueue(store, { lasting, later = setTimeout }) {
  const listeners = new Set();
  const read = () => {
    const { online, needsSignIn, waiting, conflicts } = store.status;
    const items = store.queue().map((item) => ({ ...item, title: titleOf(store, item.steps) }));
    return { mode: 'server', lasting, online, needsSignIn, waiting, refused: conflicts, items };
  };
  let shown = read();
  let timer = null;
  const show = () => { timer = null; shown = read(); listeners.forEach((tell) => tell(shown)); };
  const changed = () => {
    const now = read();
    const worse = now.waiting > shown.waiting && now.online && now.refused === shown.refused;
    if (!worse) { clearTimeout(timer); show(); } else timer ??= later(show, QUIET_MS);
  };
  store.on('queue', changed);
  store.on('change', changed);
  return { status: () => shown, onStatus: (fn) => { listeners.add(fn); return () => listeners.delete(fn); } };
}

/** Staff sign in with a short name. The accounts tools/setup-business.mjs makes are named after an address that no mail can reach. */
export function accountName(typed, staffDomain) {
  const name = typed.trim();
  return !staffDomain || name.includes('@') || name.toLowerCase() === 'admin' ? name : `${name.toLowerCase()}@${staffDomain}`;
}

export async function connectServer(baseUrl, config, { packageDocument, selfTransitions }) {
  const lasting = await canKeep();
  const signedOut = new Set();
  const api = new ApiStore({
    baseUrl, packageDocument, tenant: config.tenant ?? null, onSession: (kept) => (kept ? storage.set(SAVED, kept) : storage.remove(SAVED)),
  });
  const connection = { store: null, notes: [], signedIn: () => connection.store !== null, onSignedOut: (fn) => signedOut.add(fn) };

  // One store for as long as the page is open: it holds the only lock on this device's copy.
  let offline = null;
  let madeFor = null;
  async function enter() {
    const tenant = api.tenant ?? 'main';
    if (offline && madeFor !== tenant) throw new StoreError(400, 'This page was open for another business. Reload it, then sign in again.');
    if (!offline) {
      const persistence = lasting ? new IndexedDbPersistence(`suite-${new URL(baseUrl).host}-${tenant}`) : new MemoryPersistence();
      offline = new OfflineStore(api, {
        packageDocument, persistence, selfTransitions, timeZone: TIME_ZONE,
        // A browser refuses its own setTimeout when it is called as the method of another object.
        schedule: (fn, ms) => setTimeout(fn, ms),
      });
      madeFor = tenant;
      Object.assign(connection, watchQueue(offline, { lasting }));
      window.addEventListener('online', () => offline.sync().catch((error) => console.warn(error.message)));
    }
    connection.store = offline;
    const { id, name, roles } = api.user;
    session.update({ user: { id, name, role: roles.filter((r) => r !== 'User').join(', ') || 'No role yet', roles }, shift: null, businessDate: null });
    await followBusiness(offline, { id: tenant, name: config.name ?? tenant, parts: config.parts });
    offline.sync().catch((error) => console.warn(error.message));
    takeAlong(offline, packageDocument).catch((error) => console.warn(error.message));
  }

  Object.assign(connection, {
    signIn: async (username, password) => {
      const answer = await api.login(accountName(username, config.staffDomain), password);
      if (!answer.user) throw new StoreError(400, 'This account asks for a second step to sign in, and the suite cannot do that yet. Use an account without it.');
      await enter();
    },
    signOut: () => {
      api.logout();
      storage.remove(SAVED);
      connection.store = null;
      toasts.clear();
      signedOut.forEach((tell) => tell());
    },
    sendNow: () => offline.sync(),
    retry: (key) => offline.retry(key),
    discard: (key, note) => offline.discard(key, note),
  });

  const kept = storage.get(SAVED);
  if (kept?.user) {
    api.resume(kept);
    await enter();
  }
  return connection;
}

/** Brings what this person may read onto the device while the internet is there, one list after the other. */
async function takeAlong(store, packageDocument) {
  const lists = Object.keys(packageDocument.contentTypes).filter((type) => store.can('read', type)).map((type) => ({ type, limit: TAKE_ALONG }));
  await store.prepare(lists);
}
