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

const plain = (value) => JSON.parse(JSON.stringify(value ?? {}));
const newVisit = () => Math.random().toString(36).slice(2);
const VISITS = 60;

/**
 * Each time a screen is opened is a visit. Back and Forward come back to a visit, with what was passed to it. A menu link or a typed address starts a new
 * one that gets only what stands in the address. Some frames refuse history changes: there Back brings the filters of a list, not what was passed on.
 */
export function makeRouter(win = globalThis.window) {
  const listeners = new Set();
  const views = new Map();
  const attempt = (fn) => { try { return fn(); } catch { return undefined; } };
  const address = () => attempt(() => win.location.hash) || '';
  const replace = (state, hash) => attempt(() => { win.history.replaceState(state, '', hash); return true; });
  // What navigate gave the visit that is open. It is not in the history when it counts once only, or when the history refuses.
  let passed = null;
  let now = null;
  let fromMenu = false;

  function viewOf(visit) {
    if (!views.has(visit)) views.set(visit, { hash: '', openedFrom: null, kept: new Map(), scroll: 0 });
    if (views.size > VISITS) views.delete(views.keys().next().value);
    return views.get(visit);
  }
  /** The view this address had on the way to the open screen: a list whose entry is open now. */
  function earlier(hash) {
    for (let visit = now?.visit, steps = 0; visit && steps < VISITS; steps++) {
      const view = views.get(visit);
      if (view?.hash === hash) return view;
      visit = view?.openedFrom;
    }
    return null;
  }
  function startView(visit, hash, openedFrom, like) {
    Object.assign(viewOf(visit), { hash, openedFrom, kept: new Map(like?.kept), scroll: like?.scroll ?? 0 });
  }

  function current() {
    const hash = address();
    const state = attempt(() => win.history.state);
    if (passed && (passed.hash !== hash || (state?.visit && state.visit !== passed.visit))) passed = null;
    const { route, params } = parseHash(hash);
    const known = passed?.visit ?? state?.visit;
    const visit = known ?? (now?.hash === hash ? now.visit : newVisit());
    const isRefused = !known && !replace({ suite: {}, visit }, hash);
    if (visit !== now?.visit && !views.has(visit)) startView(visit, hash, null, isRefused && !fromMenu ? earlier(hash) : null);
    return { hash, visit, at: { route, params: { ...(passed?.params ?? state?.suite), ...params } } };
  }
  // The place on the page is brought back by the shell, once the list is there again.
  attempt(() => { win.history.scrollRestoration = 'manual'; });
  now = current();
  const tell = () => {
    const next = current();
    fromMenu = false;
    // Back fires popstate and hashchange for the same move.
    if (JSON.stringify(next) === JSON.stringify(now)) return;
    now = next;
    listeners.forEach((fn) => fn(now.at));
  };
  win.addEventListener('hashchange', tell);
  win.addEventListener('popstate', tell);

  function go(route, params, { replace: inPlace = false, once = false, fresh = false }) {
    const hash = makeHash(route, params);
    const visit = newVisit();
    const isPlain = Object.keys(params).every((name) => name === 'id');
    startView(visit, hash, inPlace ? viewOf(now.visit).openedFrom : now.visit, isPlain && !fresh ? earlier(hash) : null);
    passed = { hash, visit, params: plain(params) };
    const state = { suite: once ? {} : plain(params), visit };
    const isDone = inPlace ? replace(state, hash) : attempt(() => { win.history.pushState(state, '', hash); return true; });
    if (!isDone) attempt(() => { win.location.hash = hash; });
    tell();
    if (now.visit !== visit) { now = { hash, visit, at: { route, params } }; listeners.forEach((fn) => fn(now.at)); }
  }

  return {
    current: () => now.at,
    visit: () => now.visit,
    /** What the open visit remembers: { kept, scroll }. See kept.mjs. */
    view: () => viewOf(now.visit),
    /**
     * With `once` the values are for this opening only: Back or a reload does not bring them again. Use it for what fills in a form.
     * With `fresh` a list opens without the filter it had on the way here: for after a save, so that the filter does not hide what is new.
     * With `replace` there is no way back to the screen that is open now.
     */
    navigate: (route, params = {}, options = {}) => go(route, params, options),
    /**
     * A click on a menu link. The link of the screen that is open changes no address, so that screen is opened again if anything was passed to it or
     * chosen on it, and is otherwise left as it is with what was typed. True when nothing is left for the browser to do.
     */
    menu(route) {
      const hash = makeHash(route);
      fromMenu = now.hash !== hash;
      if (fromMenu) return false;
      if (viewOf(now.visit).kept.size > 0 || Object.keys(now.at.params).length > 0) go(route, {}, { replace: true, fresh: true });
      return true;
    },
    subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); },
  };
}
