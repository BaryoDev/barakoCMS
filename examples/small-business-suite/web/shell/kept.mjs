import { createContext, useCallback, useContext, useLayoutEffect, useState } from './ui.mjs';

/** The visit that is open and who works: { view: { kept, scroll }, owner }. */
export const Visit = createContext(null);

/**
 * State for what a person looks at: a filter, a search, a tab, the order of a table. It is there again after Back and after returning from an entry to
 * its list; a menu link starts without it. Never use it for what gets saved.
 */
export function useKept(name, initial) {
  const visit = useContext(Visit);
  const kept = visit?.view.kept;
  const key = `${visit?.owner}|${name}`;
  const [value, setValue] = useState(() => (kept?.has(key) ? kept.get(key) : typeof initial === 'function' ? initial() : initial));
  const set = useCallback((next) => setValue((old) => {
    const value = typeof next === 'function' ? next(old) : next;
    kept?.set(key, value);
    return value;
  }), [kept, key]);
  return [value, set];
}

const PATIENCE = 15000;
const BY_HAND = ['wheel', 'touchstart', 'pointerdown', 'keydown'];

/** Brings the page to where it was on this visit, as soon as the list is long enough again, unless the person scrolls first. */
export function useScrollPlace(view) {
  useLayoutEffect(() => {
    const wanted = view.scroll;
    window.scrollTo(0, 0);
    let isWaiting = wanted > 0;
    const watch = new ResizeObserver(() => reach());
    const stop = () => { isWaiting = false; watch.disconnect(); clearTimeout(timer); BY_HAND.forEach((name) => removeEventListener(name, stop, true)); };
    const reach = () => { if (isWaiting) { window.scrollTo(0, wanted); if (Math.abs(window.scrollY - wanted) < 2) stop(); } };
    const timer = isWaiting && setTimeout(stop, PATIENCE);
    if (isWaiting) { BY_HAND.forEach((name) => addEventListener(name, stop, true)); watch.observe(document.body); }
    const note = () => { if (!isWaiting) view.scroll = window.scrollY; };
    addEventListener('scroll', note, { passive: true });
    return () => { stop(); removeEventListener('scroll', note); };
  }, [view]);
}
