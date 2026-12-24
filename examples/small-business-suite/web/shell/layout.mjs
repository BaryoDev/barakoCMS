import { html, useRef, useEffect } from './ui.mjs';
import { Icon } from './icons.mjs';
import { useHotkeys } from './hotkeys.mjs';

export const classes = (...names) => names.filter(Boolean).join(' ');

export function Button({ main, danger, quiet, big, icon, busy, disabled, hotkey, onClick, type = 'button', class: extra, children, buttonRef, ...rest }) {
  const own = useRef(null);
  const ref = buttonRef ?? own;
  const off = busy || disabled;
  useHotkeys(hotkey ? { [hotkey]: () => { if (!off) ref.current?.click(); } } : {});
  // aria-disabled and not disabled: a button that goes dead while saving would throw the focus away.
  const press = (event) => (off ? event.preventDefault() : onClick?.(event));
  return html`<button ...${rest} ref=${ref} type=${type} onClick=${press} aria-disabled=${off ? 'true' : undefined} aria-busy=${busy ? 'true' : undefined}
    aria-keyshortcuts=${hotkey?.replace('Ctrl', 'Control')}
    class=${classes('button', main && 'is-main', danger && 'is-danger', quiet && 'is-quiet', big && 'is-big', extra)}>
    ${busy ? html`<${Icon} name="clock" />` : icon && html`<${Icon} name=${icon} />`}
    ${children && html`<span class="button-text">${children}</span>`}
    ${hotkey && html`<kbd aria-hidden="true">${hotkey}</kbd>`}
  </button>`;
}

export function Screen({ title, sub, main, more, wide, children }) {
  useEffect(() => { document.title = title; }, [title]);
  return html`<div class=${classes('screen', wide && 'is-wide')}>
    <header class="screen-head">
      <div class="screen-title"><h1 tabindex="-1">${title}</h1>${sub && html`<p>${sub}</p>`}</div>
      ${more && html`<div class="screen-more">${more}</div>`}
    </header>
    <div class="screen-body">${children}</div>
    ${main && html`<div class="screen-main">${main}</div>`}
  </div>`;
}

export const Stack = ({ children, tight }) => html`<div class=${classes('stack', tight && 'is-tight')}>${children}</div>`;
export const Row = ({ children, end }) => html`<div class=${classes('row', end && 'is-end')}>${children}</div>`;
export const Columns = ({ children, min = 280 }) => html`<div class="columns" style=${{ '--min': `${min}px` }}>${children}</div>`;

export function Panel({ title, action, children }) {
  return html`<section class="panel" aria-label=${title}>
    ${(title || action) && html`<header class="panel-head">${title && html`<h2>${title}</h2>`}${action}</header>`}
    ${children}
  </section>`;
}

const TONE_ICON = { good: 'check', wait: 'clock', info: 'info', bad: 'warn', neutral: 'dot' };
const toneOf = (tone) => (TONE_ICON[tone] ? tone : 'neutral');

export function Notice({ tone = 'info', title, children, action, live }) {
  return html`<div class=${`notice tone-${toneOf(tone)}`} role=${live ? (tone === 'bad' ? 'alert' : 'status') : undefined}>
    <${Icon} name=${TONE_ICON[toneOf(tone)]} />
    <div class="notice-text">${title && html`<strong>${title}</strong>`}${children && html`<div>${children}</div>`}</div>
    ${action && html`<div class="notice-action">${action}</div>`}
  </div>`;
}

export function StatusTag({ tone = 'neutral', icon, children }) {
  return html`<span class=${`tag tone-${toneOf(tone)}`}><${Icon} name=${icon ?? TONE_ICON[toneOf(tone)]} size=${15} />${children}</span>`;
}

export function Empty({ title = 'Nothing here yet', body, action, icon }) {
  return html`<div class="empty">${icon && html`<${Icon} name=${icon} size=${32} />`}<p class="empty-title">${title}</p>${body && html`<p>${body}</p>`}${action}</div>`;
}

export function Facts({ items }) {
  return html`<dl class="facts">${items.filter(Boolean).map(([label, value]) => html`<div><dt>${label}</dt><dd>${value ?? '-'}</dd></div>`)}</dl>`;
}
