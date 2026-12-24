import { html, useRef, useId } from './ui.mjs';
import { classes } from './layout.mjs';
import { money, qty } from './numbers.mjs';
import { Icon } from './icons.mjs';
import { showDate, showTime } from './dates.mjs';

export function showValue(value, type) {
  if (value === null || value === undefined || value === '') return '';
  if (type === 'money') return money(value);
  if (type === 'qty' || type === 'number') return qty(value);
  if (type === 'date') return showDate(String(value).slice(0, 10), 'plain');
  if (type === 'datetime') return showTime(value);
  return String(value);
}

export const KeyFigures = ({ children, label }) => html`<div class="figures" role="group" aria-label=${label}>${children}</div>`;

export function KeyFigure({ label, value, type, note, tone, onClick }) {
  const body = html`<span class="figure-label">${label}</span>
    <span class="figure-value">${type === 'money' && html`<small>PHP</small>`}${type ? showValue(value, type) : value}</span>
    ${note && html`<span class="figure-note">${note}</span>`}`;
  const look = classes('figure', tone && `tone-${tone}`);
  return onClick
    ? html`<button type="button" class=${look} onClick=${onClick}>${body}<${Icon} name="right" size=${18} /></button>`
    : html`<div class=${look}>${body}</div>`;
}

export function Tabs({ tabs, value, onValue, label, children }) {
  const base = useId();
  const list = useRef(null);
  const at = Math.max(0, tabs.findIndex((t) => t.id === value));
  const move = (event) => {
    const to = { ArrowRight: at + 1, ArrowLeft: at - 1, Home: 0, End: tabs.length - 1 }[event.key];
    if (to === undefined) return;
    event.preventDefault();
    const next = (to + tabs.length) % tabs.length;
    onValue(tabs[next].id);
    list.current.children[next].focus();
  };
  return html`<div class="tabs">
    <div class="tab-list" role="tablist" aria-label=${label} ref=${list} onKeyDown=${move}>
      ${tabs.map((tab, i) => html`<button key=${tab.id} type="button" role="tab" id=${`${base}-t${i}`} aria-controls=${`${base}-p`} aria-selected=${i === at ? 'true' : 'false'}
        tabindex=${i === at ? 0 : -1} onClick=${() => onValue(tab.id)}>${tab.title}${tab.count !== undefined && html`<span class="count">${tab.count}</span>`}</button>`)}
    </div>
    <div class="tab-panel" role="tabpanel" id=${`${base}-p`} aria-labelledby=${`${base}-t${at}`}>${children}</div>
  </div>`;
}

export function Stepper({ steps, current, onStep, label = 'Steps' }) {
  return html`<ol class="stepper" aria-label=${label}>
    ${steps.map((step, i) => {
      const done = i < current;
      const mark = html`<span class="step-mark">${done ? html`<${Icon} name="check" size=${16} />` : i + 1}</span><span>${step}</span>`;
      return html`<li key=${step} class=${classes(done && 'is-done', i === current && 'is-now')} aria-current=${i === current ? 'step' : undefined}>
        ${done && onStep ? html`<button type="button" onClick=${() => onStep(i)} aria-label=${`Back to ${step}`}>${mark}</button>` : html`<span class="step">${mark}</span>`}
      </li>`;
    })}
  </ol>`;
}
