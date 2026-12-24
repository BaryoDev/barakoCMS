// Reading window.localStorage can itself throw in a sandboxed frame, so it is only ever touched in here.
// Whatever is written also stays in memory: a refused write must not lose what was typed.
function openLocal() {
  try {
    const local = globalThis.localStorage;
    const probe = 'suite:probe';
    local.setItem(probe, '1');
    local.removeItem(probe);
    return local;
  } catch {
    return null;
  }
}

export function makeStorage(local = openLocal(), prefix = 'suite:') {
  const memory = new Map();
  const attempt = (fn) => { try { return fn(); } catch { return undefined; } };
  return {
    lasting: Boolean(local),
    get(key, fallback = null) {
      const text = memory.has(key) ? memory.get(key) : attempt(() => local?.getItem(prefix + key));
      if (text === null || text === undefined) return fallback;
      return attempt(() => JSON.parse(text)) ?? fallback;
    },
    set(key, value) {
      const text = JSON.stringify(value);
      memory.set(key, text);
      attempt(() => local?.setItem(prefix + key, text));
    },
    remove(key) {
      memory.delete(key);
      attempt(() => local?.removeItem(prefix + key));
    },
    keys(start = '') {
      const stored = attempt(() => Object.keys(local ?? {}).filter((k) => k.startsWith(prefix)).map((k) => k.slice(prefix.length))) ?? [];
      return [...new Set([...stored, ...memory.keys()])].filter((k) => k.startsWith(start));
    },
  };
}

export const storage = makeStorage();

const KEEP_DAYS = 14;

export function makeDrafts(store = storage, scope = () => 'device', now = () => Date.now()) {
  const keyOf = (id) => `draft:${scope()}:${id}`;
  return {
    load(id) {
      const kept = store.get(keyOf(id));
      return kept && now() - kept.at < KEEP_DAYS * 86400000 ? kept : null;
    },
    save: (id, values) => store.set(keyOf(id), { at: now(), values }),
    clear: (id) => store.remove(keyOf(id)),
    /** The keys of everything this person left half typed here. */
    mine: () => store.keys(keyOf('')),
    prune() {
      for (const key of store.keys('draft:')) {
        const kept = store.get(key);
        if (!kept || now() - kept.at >= KEEP_DAYS * 86400000) store.remove(key);
      }
    },
  };
}
