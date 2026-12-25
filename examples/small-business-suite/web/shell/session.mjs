import { useState, useEffect } from './ui.mjs';
import { today } from './dates.mjs';
import { storage, makeDrafts } from './storage.mjs';
import { newId } from './new-id.mjs';

export { newId };

/** Who is working, for which business, and the few things every screen shares. */
export function makeSession(clock = () => new Date()) {
  let state = { tenant: { id: 'demo', name: '' }, user: { id: '', name: '', role: '' }, shift: null, businessDate: null, settings: {} };
  const listeners = new Set();
  const update = (patch) => { state = { ...state, ...patch }; listeners.forEach((tell) => tell(state)); };

  // Getters, so a screen left open past midnight does not post to yesterday.
  const ctx = {
    get now() { return clock(); },
    get businessDate() { return state.businessDate ?? today(clock()); },
    get user() { return state.user; },
    get tenant() { return state.tenant; },
    get shift() { return state.shift; },
    get settings() { return state.settings; },
    id: () => newId(),
    update: ({ shift, businessDate, settings }) => update(given({ shift, businessDate, settings })),
  };
  return { get: () => state, update, ctx, subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); } };
}

const given = (patch) => Object.fromEntries(Object.entries(patch).filter(([, value]) => value !== undefined));

export const session = makeSession();
export const drafts = makeDrafts(storage, () => `${session.get().tenant.id}:${session.get().user.id}`);

export function useSession() {
  const [state, setState] = useState(session.get());
  useEffect(() => { setState(session.get()); return session.subscribe(setState); }, []);
  return state;
}
