import { framed } from './device.mjs';
import { storage } from './storage.mjs';

/** Only a page on its own secure address may keep itself for offline use. On this machine it stays off unless config.json says "offline": true. */
export function mayKeep(config = {}, win = window) {
  if (config.offline === false || framed(win) || !win.isSecureContext || !win.navigator.serviceWorker) return false;
  const local = ['localhost', '127.0.0.1', '[::1]'].includes(win.location.hostname);
  return config.offline === true || !local;
}

let state = 'off';
const listeners = new Set();
const change = (next) => { state = next; listeners.forEach((tell) => tell(state)); };
/** 'off' (not allowed here), 'getting', 'kept' or 'not-kept' */
export const offlineState = () => state;
export function onOffline(fn) { listeners.add(fn); return () => listeners.delete(fn); }

const TAKE_ALONG = 1000;
let lists = 'off';
/** 'off' (the practice copy), 'getting' or 'here': whether what this person may read is on the device. */
export const listsState = () => lists;

/**
 * Brings what this person may read onto the device while the internet is there, one list after the other. Prices, settings and people come
 * first: without them nothing can be entered. What a lost connection cut short goes on when it is back.
 */
export function bringLists(store, packageDocument) {
  const isRecord = (type) => Boolean(packageDocument.contentTypes[type].lifecycle || packageDocument.numbering?.[type]);
  const left = Object.keys(packageDocument.contentTypes).filter((type) => store.can('read', type)).sort((a, b) => isRecord(a) - isRecord(b));
  let going = false;
  const go = async () => {
    if (going || left.length === 0) return;
    going = true;
    while (left.length > 0 && await isHere(store, left[0])) left.shift();
    going = false;
    if (left.length === 0) { lists = 'here'; storage.set('lists-here', store.user?.id); change(state); }
  };
  lists = storage.get('lists-here') === store.user?.id ? 'here' : 'getting';
  change(state);
  const off = store.on('queue', ({ online }) => { if (online) go(); });
  go();
  return () => { off(); left.length = 0; };
}

/** A list the server refuses is as good as here: asking again gives the same answer. */
async function isHere(store, type) {
  try {
    return !(await store.list(type, { limit: TAKE_ALONG })).fromDevice;
  } catch (error) {
    console.warn(`${type}: ${error.message}`);
    return true;
  }
}

export async function keepForOffline(config) {
  if (!mayKeep(config)) return;
  change(storage.get('offline-kept') ? 'kept' : 'getting');
  try {
    navigator.serviceWorker.addEventListener('message', (event) => {
      if (event.data?.type === 'kept') { storage.set('offline-kept', true); change('kept'); }
      if (event.data?.type === 'not-kept' && state !== 'kept') change('not-kept');
    });
    await navigator.serviceWorker.register('./sw.js');
    const ready = await navigator.serviceWorker.ready;
    const urls = performance.getEntriesByType('resource').map((e) => e.name.split(/[?#]/)[0]).filter((u) => !u.includes('/api/') && !u.endsWith('/sw.js'));
    ready.active.postMessage({ type: 'refresh', urls });
  } catch {
    if (state !== 'kept') change('not-kept');
  }
}
