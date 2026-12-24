const SAFE_ID = /^[A-Za-z0-9]+(-[A-Za-z0-9]+)*$/;

// A hosting page may pass on only plain names, so an address holds letters, digits and hyphens: #hotel-folio or #hotel-folio--<id>.
export function parseHash(hash) {
  const text = String(hash ?? '').replace(/^#/, '');
  const at = text.indexOf('--');
  const route = at < 0 ? text : text.slice(0, at);
  const id = at < 0 ? '' : text.slice(at + 2);
  if (!SAFE_ID.test(route)) return { route: '', params: {} };
  return { route, params: SAFE_ID.test(id) ? { id } : {} };
}

export function makeHash(route, params = {}) {
  const id = params.id === undefined || params.id === null ? '' : String(params.id);
  return SAFE_ID.test(id) ? `#${route}--${id}` : `#${route}`;
}

export function makeRouter(win = globalThis.window) {
  const listeners = new Set();
  const kept = new Map();
  const attempt = (fn) => { try { return fn(); } catch { return undefined; } };
  const current = () => {
    const hash = attempt(() => win.location.hash) || '';
    const { route, params } = parseHash(hash);
    const extra = attempt(() => win.history.state?.suite) ?? kept.get(hash) ?? {};
    return { route, params: { ...extra, ...params } };
  };
  let now = current();
  const tell = () => {
    const next = current();
    // Back fires popstate and hashchange for the same move.
    if (JSON.stringify(next) === JSON.stringify(now)) return;
    now = next;
    listeners.forEach((fn) => fn(now));
  };
  win.addEventListener('hashchange', tell);
  win.addEventListener('popstate', tell);

  return {
    current: () => now,
    navigate(route, params = {}, { replace = false } = {}) {
      const hash = makeHash(route, params);
      kept.set(hash, params);
      const state = { suite: JSON.parse(JSON.stringify(params)) };
      // Some frames refuse history changes; the plain hash still works there and the params come from memory.
      const done = attempt(() => { win.history[replace ? 'replaceState' : 'pushState'](state, '', hash); return true; });
      if (!done || attempt(() => win.location.hash) !== hash) attempt(() => { win.location.hash = hash; });
      tell();
      if (now.route !== route) { now = { route, params }; listeners.forEach((fn) => fn(now)); }
    },
    subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); },
  };
}
