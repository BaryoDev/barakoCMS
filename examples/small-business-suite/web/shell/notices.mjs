import { html, useState, useEffect, useLayoutEffect, useRef } from './ui.mjs';
import { Icon } from './icons.mjs';
import { Button } from './layout.mjs';
import { errorText } from './errors.mjs';

const MOST_ERRORS = 2;

// Messages never leave on a timer: a person called away must still find out what was saved.
export function makeToasts() {
  let list = [];
  let next = 1;
  const listeners = new Set();
  const change = (fn) => { list = fn(list); listeners.forEach((tell) => tell(list)); };
  function add(tone, message) {
    const shown = typeof message === 'string' ? { title: message } : message;
    if (!shown) return 0;
    const id = next++;
    // News makes room for newer news. An error leaves only when it is closed, or when two newer ones push it out.
    change((now) => [...now.filter((t) => t.tone === 'bad').slice(tone === 'bad' ? 1 - MOST_ERRORS : 0), ...now.filter((t) => tone === 'bad' && t.tone !== 'bad'), { ...shown, id, tone }]);
    return id;
  }
  return {
    good: (message) => add('good', message),
    info: (message) => add('info', message),
    bad: (error) => {
      const { title, detail, todo } = error?.title ? error : errorText(error);
      return add('bad', { title, detail: [detail, todo].filter(Boolean).join(' ') });
    },
    close: (id) => change((now) => now.filter((t) => t.id !== id)),
    /** News follows a person to the next screen, where a save often leads, and is gone on the one after that. */
    moved: () => change((now) => now.filter((t) => t.tone === 'bad' || !t.moved).map((t) => ({ ...t, moved: true }))),
    /** News of an entry that was to be sent later turns into what went wrong when the server refuses it. key: the entry it is about. */
    refused: (key, why) => {
      const about = (toast) => toast.key === key && toast.tone !== 'bad';
      if (list.some(about)) change((now) => now.map((toast) => (about(toast) ? { id: toast.id, tone: 'bad', key, title: `Not accepted: ${toast.title}`, detail: `${why} It is not saved on the server. Press "Not accepted" to settle it.` } : toast)));
    },
    clear: () => change(() => []),
    list: () => list,
    subscribe(fn) { listeners.add(fn); return () => listeners.delete(fn); },
  };
}

export const toasts = makeToasts();
export const useToast = () => toasts;

function Toast({ toast, close }) {
  const act = (fn) => async () => { close(); try { await fn(); } catch (error) { toasts.bad(error); } };
  return html`<li class=${`toast tone-${toast.tone}`} role=${toast.tone === 'bad' ? 'alert' : 'status'}>
    <${Icon} name=${{ good: 'check', bad: 'warn' }[toast.tone] ?? 'info'} size=${22} />
    <div class="toast-text"><strong>${toast.title}</strong>${toast.detail && html`<p>${toast.detail}</p>`}</div>
    <${Button} quiet icon="close" class="toast-close" aria-label=${`Close message: ${toast.title}`} onClick=${close} />
    ${(toast.open || toast.undo) && html`<div class="toast-actions">
      ${toast.open && html`<${Button} quiet onClick=${act(toast.open)}>${toast.openLabel ?? 'Open'}<//>`}
      ${toast.undo && html`<${Button} quiet icon="undo" onClick=${act(toast.undo)}>${toast.undoLabel ?? 'Undo'}<//>`}
    </div>`}
  </li>`;
}

/** Tells the style sheet how high the messages are, so that whatever sticks to the bottom moves up and nothing stays under them. */
function useReservedRoom(holder, wanted, shown, aside) {
  const height = () => (holder.current && getComputedStyle(holder.current).position === 'sticky' ? holder.current.offsetHeight : 0);
  const measure = () => document.documentElement.style.setProperty('--messages', `${height()}px`);
  useLayoutEffect(() => {
    if (!wanted) return;
    measure();
    const at = document.activeElement;
    if (at?.closest('.content') && !document.querySelector('dialog[open]')) at.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }, [shown.length, shown.at(-1)?.id]);
  useLayoutEffect(() => { if (wanted) measure(); }, [aside]);
  useEffect(() => {
    if (!wanted) return undefined;
    const watch = new ResizeObserver(measure);
    watch.observe(holder.current);
    return () => { watch.disconnect(); document.documentElement.style.removeProperty('--messages'); };
  }, []);
}

/** Good news has been seen once somebody moves the page with a finger. On a phone it then waits at the end of the page, off the list they read. An error stays where it is. */
function useSteppedAside(holder, wanted, shown) {
  const [seen, setSeen] = useState(0);
  const last = shown.at(-1)?.id ?? 0;
  useEffect(() => {
    if (!wanted || last === 0) return undefined;
    const moved = (event) => { if (!holder.current?.contains(event.target)) setSeen(last); };
    window.addEventListener('touchmove', moved, { passive: true });
    return () => window.removeEventListener('touchmove', moved);
  }, [last]);
  return last > 0 && seen === last && shown.every((toast) => toast.tone !== 'bad');
}

/** reserve: this is the list at the foot of the page, not one inside a dialog. */
export function ToastList({ since = 0, reserve = false }) {
  const [list, setList] = useState(toasts.list());
  useEffect(() => { setList(toasts.list()); return toasts.subscribe(setList); }, []);
  const shown = list.filter((t) => t.id > since);
  const holder = useRef(null);
  const aside = useSteppedAside(holder, reserve, shown);
  useReservedRoom(holder, reserve, shown, aside);
  return html`<ul class=${aside ? 'toasts is-aside' : 'toasts'} ref=${holder} aria-label="Messages">${shown.map((t) => html`<${Toast} key=${t.id} toast=${t} close=${() => toasts.close(t.id)} />`)}</ul>`;
}
