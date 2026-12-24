import { ApiStore } from '../engine/api-store.mjs';
import { OfflineStore } from '../engine/offline-store.mjs';
import { IndexedDbPersistence, MemoryPersistence, StoreError } from '../engine/local-store.mjs';
import { followBusiness, canKeep, TIME_ZONE } from './connect.mjs';
import { session, drafts } from './session.mjs';
import { storage } from './storage.mjs';
import { toasts } from './notices.mjs';
import { bringLists } from './offline.mjs';
import { moveToShift, openLateShift, placesFor, sendLateShift } from './closed-shift.mjs';
import { today } from './dates.mjs';
import { refusalWords } from './errors.mjs';
import { money, qty } from './numbers.mjs';

const SAVED = 'server-session';
// A send that takes less than this is not worth a word: the status would flicker at every save.
const QUIET_MS = 1500;
// They may look at what others left waiting on a device, enter it again or take it out.
const SUPERVISORS = ['Owner', 'Supervisor'];
// Not left on a shared device by a sign-out, not even in an entry that waits: the server takes each of these entries without it.
const PERSONAL = ['customer.IdNumber', 'customer.BirthDate', 'booking.IdShown'];
// The rules refuse a discount without these, so they wait with the entry. They go as soon as it is sent or taken out.
const NEEDED = ['folioLine.DiscountIds', 'saleLine.DiscountIds', 'basicGoodsUse.IdNumber'];

// How saves wait for each other says nothing to the person who made the entry.
const ofPeople = (steps) => {
  const turns = new Set(steps.filter((step) => step.contentType === 'turn').map((step) => step.id));
  return steps.filter((step) => !turns.has(step.id));
};
const titleOf = (store, { steps: all, status }) => {
  if (status === 'other') return 'An entry of somebody else';
  const steps = ofPeople(all);
  const made = steps.find((step) => step.op === 'create');
  const name = made ? store.definition(made.contentType)?.displayName ?? made.contentType : 'Change of status';
  return steps.length > 1 ? `${name}, with ${steps.length - 1} more` : name;
};

const TOLD = ['Booking', 'Customer', 'GuestName', 'CustomerName', 'Item', 'Description', 'Room', 'Night', 'Method', 'Reference', 'Qty', 'UnitPrice', 'Amount'];
const NAMES = ['GuestName', 'Name', 'Code', 'Number'];
const AMOUNTS = new Set(['Qty', 'UnitPrice', 'Amount']);
const LINES_TOLD = 6;

/** What was entered in a queued batch, a line for each entry, so that it can be found in the drawer or entered anew. */
export async function linesOf(store, steps) {
  const nameOf = async (id) => {
    const inside = steps.find((step) => step.op === 'create' && step.id === id);
    const data = inside?.data ?? (await store.get(id).catch(() => null))?.data ?? {};
    return NAMES.map((name) => data[name]).find(Boolean) ?? null;
  };
  const lineOf = async ({ contentType, data }) => {
    const type = store.definition(contentType);
    const told = await Promise.all(TOLD.filter((name) => data[name] != null && data[name] !== '').map(async (name) => {
      const field = type?.fields.find((one) => one.name === name);
      if (field?.type === 'reference') return nameOf(data[name]);
      return AMOUNTS.has(name) ? `${(field?.displayName ?? name).toLowerCase()} ${name === 'Qty' ? qty(data[name]) : money(data[name])}` : String(data[name]);
    }));
    const words = [...new Set(told.filter(Boolean))].join(', ');
    return words && `${type?.displayName ?? contentType}: ${words}`;
  };
  const made = await Promise.all(steps.filter((step) => step.op === 'create').map(lineOf));
  const lines = made.filter(Boolean);
  return lines.length > LINES_TOLD ? [...lines.slice(0, LINES_TOLD), `and ${lines.length - LINES_TOLD} more`] : lines;
}

async function openShifts(store) {
  const [shifts, staff] = await Promise.all([store.list('shift', { state: 'Open' }), store.list('staff').catch(() => [])]);
  return shifts.map(({ id, data }) => ({ id, day: data.BusinessDate, label: [data.Drawer, staff.find((one) => one.id === data.Cashier)?.data.Name, data.BusinessDate].filter(Boolean).join(', ') }));
}

/** The shell's view of an OfflineStore: status in the words the status line uses, and what a person can do about it. */
export function watchQueue(store, { lasting, later = setTimeout, clockAhead = () => null }) {
  const listeners = new Set();
  const read = () => {
    const { online, slow = false, needsSignIn, waiting, conflicts, others = 0 } = store.status;
    const items = store.queue().map((item) => ({ ...item, title: titleOf(store, item), message: refusalWords(item.message, (type) => store.definition(type)) }));
    return { mode: 'server', lasting, online, slow, needsSignIn, waiting, refused: conflicts, others, items, clockAhead: clockAhead() };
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
  return { status: () => shown, statusChanged: show, onStatus: (fn) => { listeners.add(fn); return () => listeners.delete(fn); } };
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
    onClock: () => connection.statusChanged?.(),
  });
  const connection = { store: null, notes: [], signedIn: () => connection.store !== null, onSignedOut: (fn) => signedOut.add(fn) };

  // One store for as long as the page is open: it holds the only lock on this device's copy.
  let offline = null;
  let madeFor = null;
  let stopBringing = () => {};
  async function enter() {
    const tenant = api.tenant ?? 'main';
    if (offline && madeFor !== tenant) throw new StoreError(400, 'This page was open for another business. Reload it, then sign in again.');
    if (!offline) {
      const persistence = lasting ? new IndexedDbPersistence(`suite-${new URL(baseUrl).host}-${tenant}`) : new MemoryPersistence();
      offline = new OfflineStore(api, { packageDocument, persistence, selfTransitions, timeZone: TIME_ZONE, supervisors: SUPERVISORS, personal: PERSONAL, needed: NEEDED });
      madeFor = tenant;
      Object.assign(connection, watchQueue(offline, { lasting, clockAhead: () => api.clockAhead }));
      window.addEventListener('online', () => offline.sync().catch((error) => console.warn(error.message)));
    }
    await offline.belongTo(api.user.id);
    connection.store = offline;
    const { id, name, roles } = api.user;
    session.update({ user: { id, name, role: roles.filter((r) => r !== 'User').join(', ') || 'No role yet', roles }, shift: null, businessDate: null });
    await followBusiness(offline, { id: tenant, name: config.name ?? tenant, parts: config.parts });
    offline.sync().catch((error) => console.warn(error.message));
    stopBringing();
    stopBringing = bringLists(offline, packageDocument);
  }

  Object.assign(connection, {
    signIn: async (username, password) => {
      const answer = await api.login(accountName(username, config.staffDomain), password);
      if (!answer.user) throw new StoreError(400, 'This account asks for a second step to sign in, and the suite cannot do that yet. Use an account without it.');
      await enter();
    },
    /** Typing is kept when the session merely ran out, for then the same person comes back to it. */
    signOut: async ({ keepTyping = false } = {}) => {
      const mine = drafts.mine();
      api.logout();
      stopBringing();
      if (!keepTyping) mine.forEach((key) => storage.remove(key));
      storage.remove('lists-here');
      storage.remove(SAVED);
      connection.store = null;
      toasts.clear();
      signedOut.forEach((tell) => tell());
      await offline.belongTo(null);
    },
    sendNow: () => offline.sync(),
    linesOf: (steps) => linesOf(offline, steps),
    placesFor: async (day) => placesFor(day, await openShifts(offline), today()),
    /** agree(shift id) gives the approval of the owner or a supervisor, for a place that is marked late. */
    moveToShift: async (from, place, { day, reason, agree }) => {
      const id = crypto.randomUUID();
      const to = place.value === 'new' ? await openLateShift(offline, { from, day, id, ...(place.late && await agree(id)) }) : place.value;
      return moveToShift(offline, { from, to, day: place.day, reason });
    },
    sendLateShift: (key, shift, agreed) => sendLateShift(offline, { key, shift, ...agreed }),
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
