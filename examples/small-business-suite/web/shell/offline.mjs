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
