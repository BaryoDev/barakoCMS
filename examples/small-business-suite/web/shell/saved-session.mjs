import { storage } from './storage.mjs';

const KEY = 'server-session';

/** The session of whoever is signed in to a server on this device: { user: { id, username, name, roles }, tenant, and the tokens }. Null in the practice copy. */
export function savedSession() {
  const kept = storage.get(KEY);
  return kept?.user ? kept : null;
}

/** What an ApiStore gives its onSession. Null forgets it. */
export const keepSession = (session) => (session ? storage.set(KEY, session) : storage.remove(KEY));
