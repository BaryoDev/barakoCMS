import { ApiStore } from '../engine/api-store.mjs';
import { OfflineStore, dependsOn, idsOf } from '../engine/offline-store.mjs';
import { CLOSED_SHIFT, stillIn } from '../engine/still-in.mjs';
import { IndexedDbPersistence, MemoryPersistence, StoreError } from '../engine/local-store.mjs';
import { followBusiness, canKeep, TIME_ZONE } from './connect.mjs';
import { session, drafts } from './session.mjs';
import { keepSession, savedSession } from './saved-session.mjs';
import { storage } from './storage.mjs';
import { toasts } from './notices.mjs';
import { bringLists } from './offline.mjs';
import { moveToShift, openLateShift, placesFor, sendLateShift } from './closed-shift.mjs';
import { today } from './dates.mjs';
import { FITS_AGAIN, refusalWords } from './errors.mjs';
import { canEnterAgain, sendAgainAs, workOutAgain } from './enter-again.mjs';
import { entryWords } from './entry-words.mjs';

// A send that takes less than this is not worth a word: the status would flicker at every save.
const QUIET_MS = 1500;
// They may look at what others left waiting on a device, enter it again or take it out.
const SUPERVISORS = ['Owner', 'Supervisor'];
// Not left on a shared device by a sign-out, not even in an entry that waits: the server takes each of these entries without it.
const PERSONAL = ['customer.IdNumber', 'customer.BirthDate', 'booking.IdShown'];
// The rules refuse a discount without these, so they wait with the entry. They go as soon as it is sent or taken out.
const NEEDED = ['folioLine.DiscountIds', 'saleLine.DiscountIds', 'basicGoodsUse.IdNumber'];
const NOT_KEPT = [...PERSONAL, ...NEEDED];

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

/** What was typed in a queued batch, a line for each entry. On paper the ID numbers are left out, as they are when it is taken out. */
export const linesOf = (store, steps, { onPaper = false } = {}) => entryWords(store, steps, { leaveOut: onPaper ? NOT_KEPT : [] });
export const hasIdNumbers = (steps) => steps.some(({ data, contentType }) => NOT_KEPT.some((one) => one.startsWith(`${contentType}.`) && data?.[one.split('.')[1]]));

/**
 * The later entries that wait behind this one, and what becomes of each when it is taken out: 'refused' when it uses something that was made here,
 * 'waits' when it is then behind another one that is stuck, or 'sent'.
 */
export function behindOf(queue, key) {
  const createdIn = (steps) => steps.filter((step) => step.op === 'create').map((step) => step.id);
  const taken = queue.find((item) => item.key === key);
  const [gone, behind, stuck, found] = [new Set(createdIn(taken.steps)), [idsOf(taken.steps)], [], []];
  for (const item of queue.slice(queue.indexOf(taken) + 1)) {
    const ids = idsOf(item.steps);
    if (item.status === 'conflict') stuck.push(ids);
    if (item.status === 'conflict' || !behind.some((earlier) => dependsOn(ids, earlier))) continue;
    behind.push(ids);
    const becomes = ids.names.some((id) => gone.has(id)) ? 'refused' : stuck.some((earlier) => dependsOn(ids, earlier)) ? 'waits' : 'sent';
    if (becomes === 'refused') createdIn(item.steps).forEach((id) => gone.add(id));
    if (becomes !== 'sent') stuck.push(ids);
    found.push({ ...item, becomes });
  }
  return found;
}

/** What was taken out on this device, the last one first, with all that was typed in it. */
export async function takenOut(store) {
  const entries = store.history().sort((a, b) => (a.discardedAt < b.discardedAt ? 1 : -1));
  return Promise.all(entries.map(async (entry) => ({ ...entry, title: titleOf(store, entry), lines: await linesOf(store, entry.steps, { onPaper: true }) })));
}

/** What a refused entry comes to on the account as it is now, with what others wrote there since in words. */
async function lookAgain(store, key, ctx) {
  const inWords = async (error, { meanwhile = [], ...made }) => ({
    ...made, error, meanwhile: await Promise.all(meanwhile.map(async (one) => ({ ...one, line: (await linesOf(store, [{ op: 'create', contentType: one.type, id: one.id, data: one.data }]))[0] }))),
  });
  return workOutAgain(store, key, ctx).then((made) => inWords(null, made), (error) => inWords(error, { meanwhile: error.meanwhile }));
}

async function openShifts(store) {
  const [shifts, staff] = await Promise.all([stillIn(store, 'shift', { state: 'Open', ended: CLOSED_SHIFT }), store.list('staff').catch(() => [])]);
  return shifts.map(({ id, data }) => ({ id, day: data.BusinessDate, label: [data.Drawer, staff.find((one) => one.id === data.Cashier)?.data.Name, data.BusinessDate].filter(Boolean).join(', ') }));
}

/** The shell's view of an OfflineStore: status in the words the status line uses, and what a person can do about it. */
export function watchQueue(store, { lasting, later = setTimeout, clockAhead = () => null, news = toasts }) {
  const listeners = new Set();
  const read = () => {
    const { online, slow = false, needsSignIn, waiting, conflicts, others = 0 } = store.status;
    const definitionOf = (type) => store.definition(type);
    const items = store.queue().map((item) => {
      const again = canEnterAgain(item, definitionOf);
      return { ...item, title: titleOf(store, item), again, message: again ? FITS_AGAIN : refusalWords(item.message, definitionOf) };
    });
    return { mode: 'server', lasting, online, slow, needsSignIn, waiting, refused: conflicts, others, items, clockAhead: clockAhead() };
  };
  let shown = read();
  let timer = null;
  const show = () => { timer = null; shown = read(); listeners.forEach((tell) => tell(shown)); };
  const changed = () => {
    const now = read();
    now.items.filter((item) => item.status === 'conflict').forEach((item) => news.refused(item.key, item.message));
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
    baseUrl, packageDocument, tenant: config.tenant ?? null, onSession: keepSession,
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
      keepSession(null);
      connection.store = null;
      toasts.clear();
      signedOut.forEach((tell) => tell());
      await offline.belongTo(null);
    },
    sendNow: () => offline.sync(),
    linesOf: (steps, options) => linesOf(offline, steps, options),
    behindOf: (key) => behindOf(offline.queue(), key).map((item) => ({ ...item, title: titleOf(offline, item) })),
    takenOut: () => takenOut(offline),
    hasIdNumbers,
    placesFor: async (day) => placesFor(day, await openShifts(offline), today()),
    /** agree(shift id) gives the approval of the owner or a supervisor, for a place that is marked late. */
    moveToShift: async (from, place, { day, reason, agree }) => {
      const id = crypto.randomUUID();
      const to = place.value === 'new' ? await openLateShift(offline, { from, day, id, ...(place.late && await agree(id)) }) : place.value;
      return moveToShift(offline, { from, to, day: place.day, reason });
    },
    lookAgain: (key, ctx) => lookAgain(offline, key, ctx),
    sendAgainAs: (made) => sendAgainAs(offline, made),
    sendLateShift: (key, shift, agreed) => sendLateShift(offline, { key, shift, ...agreed }),
    retry: (key) => offline.retry(key),
    discard: (key, note) => offline.discard(key, note),
  });

  const kept = savedSession();
  if (kept) {
    api.resume(kept);
    await enter();
  }
  return connection;
}
