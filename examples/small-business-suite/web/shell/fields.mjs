import { html, useState, useRef, useId, useEffect } from './ui.mjs';
import { Button, classes } from './layout.mjs';
import { dec } from '../engine/decimal.mjs';
import { parseMoney, parseQuantity, checkMoney, checkQuantity, money, qty } from './numbers.mjs';
import { addDays, datePresets, daysBetween, isDay, showDate, today } from './dates.mjs';

export const isEmpty = (v) => v === '' || v === null || v === undefined;

/** Lets a field refuse its own value when the form is saved, so a screen cannot forget to check it. */
function useOwnCheck(form, name, check) {
  const latest = useRef(check);
  latest.current = check;
  useEffect(() => {
    if (!form || !name) return undefined;
    form.checks.set(name, () => latest.current());
    return () => form.checks.delete(name);
  }, [form, name]);
}

/** The label, hint and error around a control, and the control's own check for the form. */
export function useField({ label, hint, error, required, hideLabel, name, form, value, own, missing = 'Fill this in.' }) {
  const id = useId();
  useOwnCheck(form, name, () => own?.() || (required && isEmpty(value) ? missing : ''));
  const about = [hint && `${id}-hint`, error && `${id}-error`].filter(Boolean).join(' ') || undefined;
  const control = { id, name, 'aria-describedby': about, 'aria-invalid': error ? 'true' : undefined, 'aria-required': required ? 'true' : undefined };
  const wrap = (body, extra) => html`<div class=${classes('field', error && 'is-wrong', extra)}>
    <label for=${id} class=${hideLabel ? 'unseen' : undefined}>${label}${!required && form && !hideLabel && html` <span class="optional">optional</span>`}</label>
    ${body}
    ${hint && html`<p class="hint" id=${`${id}-hint`}>${hint}</p>`}
    ${error && html`<p class="error" id=${`${id}-error`}>${error}</p>`}
  </div>`;
  return { id, control, wrap };
}

const enter = (onEnter) => (event) => {
  if (event.key !== 'Enter' || !onEnter) return;
  event.preventDefault();
  onEnter(event);
};

export function TextInput(props) {
  const { value, onValue, multiline, type = 'text', placeholder, autoComplete = 'off', inputRef, onEnter, disabled, autoFocus, maxLength } = props;
  const { control, wrap } = useField(props);
  const common = { ...control, value: value ?? '', placeholder, disabled, ref: inputRef, autofocus: autoFocus, maxlength: maxLength, onInput: (e) => onValue(e.currentTarget.value) };
  return wrap(multiline
    ? html`<textarea rows="3" ...${common}></textarea>`
    : html`<input type=${type} autocomplete=${autoComplete} ...${common} onKeyDown=${enter(onEnter)} />`);
}

/** Coming into a box marks what is in it, so typing replaces it. A click after that puts the cursor where it lands. */
export function useSelectAll(before = () => {}) {
  const fresh = useRef(false);
  return {
    onFocus: (event) => { before(event.currentTarget); event.currentTarget.select(); fresh.current = true; },
    onMouseUp: (event) => { if (fresh.current) { event.preventDefault(); event.currentTarget.select(); } fresh.current = false; },
    onKeyUp: () => { fresh.current = false; },
  };
}

/** While typing, the box shows exactly what was typed; the value handed on is the number it means. */
function NumberInput({ parse, check, plain, pretty, before, after, stepBy, ...props }) {
  const { value, onValue, disabled, inputRef, onEnter, autoFocus, big } = props;
  const [typed, setTyped] = useState(null);
  const [left, setLeft] = useState(false);
  const sent = useRef(null);
  const text = String(value ?? '');
  const readable = !parse(text).error;
  const own = () => (isEmpty(value) ? '' : check(text));
  const error = props.error || (left && typed === null ? own() : '');
  const { id, control, wrap } = useField({ ...props, error, own });
  const editing = typed !== null && text === sent.current;
  const shown = editing ? typed : typed !== null ? (readable ? plain(text) : text) : (readable ? pretty(text) : text);

  const all = useSelectAll((box) => {
    sent.current = text;
    // Set on the box at once and not only at the next redraw: a fast hand types its first digit before that.
    box.value = readable ? plain(text) : text;
    setTyped(box.value);
  });
  const type = (event) => {
    const next = event.currentTarget.value;
    const parsed = parse(next);
    sent.current = parsed.error ? next : parsed.value;
    setTyped(next);
    onValue(sent.current);
  };
  const step = (by) => {
    const at = readable && !isEmpty(value) ? dec(parse(text).value) : dec(0);
    const next = at.add(dec(by).mul(dec(stepBy)));
    if (props.min !== undefined && next.cmp(dec(props.min)) < 0) return;
    if (props.max !== undefined && next.cmp(dec(props.max)) > 0) return;
    onValue(parse(next.toString()).value ?? next.toString());
  };
  const arrows = (event) => {
    if (stepBy && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
      event.preventDefault();
      step(event.key === 'ArrowUp' ? 1 : -1);
      return;
    }
    enter(onEnter)(event);
  };
  const about = html`<span class=${classes('number', big && 'is-big', disabled && 'is-off')}>
    ${before && html`<span class="unit" aria-hidden="true">${before}</span>`}
    <input ...${control} type="text" inputmode="decimal" autocomplete="off" autofocus=${autoFocus} ref=${inputRef} disabled=${disabled} value=${shown}
      ...${all} onInput=${type} onBlur=${() => { setTyped(null); setLeft(true); }} onKeyDown=${arrows} />
    ${after && html`<span class="unit" aria-hidden="true">${after}</span>`}
  </span>`;
  if (!props.buttons) return wrap(about, 'is-number');
  return wrap(html`<span class="with-buttons">
    <${Button} icon="minus" aria-label=${`Less: ${props.label}`} aria-controls=${id} disabled=${disabled} onClick=${() => step(-1)} />
    ${about}
    <${Button} icon="plus" aria-label=${`More: ${props.label}`} aria-controls=${id} disabled=${disabled} onClick=${() => step(1)} />
  </span>`, 'is-number');
}

export function MoneyInput({ min, max, allowNegative, currency = 'PHP', ...props }) {
  const rules = { min, max, allowNegative: allowNegative ?? (min !== undefined && dec(min).cmp(0) < 0) };
  return html`<${NumberInput} missing="Type an amount." ...${props} min=${min} max=${max} before=${currency} pretty=${money} plain=${(t) => parseMoney(t, rules).value ?? ''}
    parse=${(t) => parseMoney(t, rules)} check=${(t) => checkMoney(t, rules)} />`;
}

export function QuantityInput({ places = 3, unit, min = 0, max, step = 1, ...props }) {
  const rules = { places, min, max, allowNegative: dec(min).cmp(0) < 0 };
  return html`<${NumberInput} missing="Type a quantity." ...${props} min=${min} max=${max} after=${unit} stepBy=${step} pretty=${qty} plain=${(t) => t}
    parse=${(t) => parseQuantity(t, rules)} check=${(t) => checkQuantity(t, rules)} />`;
}

export function DateInput(props) {
  const { value, onValue, min, max, buttons, disabled, autoFocus } = props;
  const within = (day) => !((min && day < min) || (max && day > max));
  const own = () => {
    if (isEmpty(value) || within(value)) return '';
    return min && value < min ? `Choose ${showDate(min)} or later.` : `Choose ${showDate(max)} or earlier.`;
  };
  const { control, wrap } = useField({ missing: 'Choose a date.', ...props, own, error: props.error || own() });
  const go = (day) => { if (within(day)) onValue(day); };
  const base = isDay(value) ? value : today();
  const box = html`<input ...${control} type="date" value=${value ?? ''} min=${min} max=${max} disabled=${disabled} autofocus=${autoFocus} onInput=${(e) => onValue(e.currentTarget.value)} />`;
  return wrap(html`
    ${buttons ? html`<span class="with-buttons">
      <${Button} icon="left" aria-label="Day before" disabled=${disabled} onClick=${() => go(addDays(base, -1))} />${box}
      <${Button} icon="right" aria-label="Day after" disabled=${disabled} onClick=${() => go(addDays(base, 1))} />
      <${Button} disabled=${disabled} onClick=${() => go(today())}>Today<//>
    </span>` : box}
    <p class="read-back">${showDate(value) || 'No date chosen'}</p>`, 'is-date');
}

export function DateRange({ label = 'Dates', value, onValue, nights, presets = !nights, error, min, max, disabled, required, name, form }) {
  const { from = '', to = '' } = value ?? {};
  const count = isDay(from) && isDay(to) ? daysBetween(from, to) : null;
  const least = nights ? 1 : 0;
  const wrongWay = count !== null && count < least;
  const problem = error || (wrongWay ? (nights ? 'The day they leave must be after the day they arrive.' : 'The last day is before the first day.') : '');
  useOwnCheck(form, name, () => (wrongWay ? problem : required && count === null ? 'Choose both dates.' : ''));
  // Moving the first day past the last one keeps the length of stay, so a changed arrival never needs two corrections.
  const start = (day) => onValue({ from: day, to: isDay(day) && isDay(to) && count !== null && daysBetween(day, to) < least ? addDays(day, Math.max(count, least)) : to });
  const size = count === null || wrongWay ? '' : nights ? `${count} ${count === 1 ? 'night' : 'nights'}` : `${count + 1} ${count === 0 ? 'day' : 'days'}`;
  return html`<fieldset class=${classes('range', problem && 'is-wrong')}>
    <legend>${label}${size && html` <span class="range-size">${size}</span>`}</legend>
    ${presets && html`<div class="presets">${datePresets(today()).map((p) => html`<button type="button" class="chip" key=${p.id} disabled=${disabled}
      aria-pressed=${p.from === from && p.to === to ? 'true' : 'false'} onClick=${() => onValue({ from: p.from, to: p.to })}>${p.label}</button>`)}</div>`}
    <div class="range-boxes">
      <${DateInput} label=${nights ? 'Arrive' : 'From'} name=${name} value=${from} onValue=${start} min=${min} max=${max} disabled=${disabled} />
      <${DateInput} label=${nights ? 'Leave' : 'To'} value=${to} onValue=${(day) => onValue({ from, to: day })} max=${max} disabled=${disabled} />
    </div>
    ${problem && html`<p class="error" role="status">${problem}</p>`}
  </fieldset>`;
}

const asOption = (o) => (typeof o === 'object' ? o : { value: String(o), label: String(o) });

export function Select(props) {
  const { value, onValue, options, placeholder = 'Choose one', disabled, autoFocus } = props;
  const { control, wrap } = useField({ missing: 'Choose one.', ...props });
  const list = options.map(asOption);
  const known = list.some((o) => String(o.value) === String(value ?? ''));
  return wrap(html`<select ...${control} disabled=${disabled} autofocus=${autoFocus} value=${value ?? ''} onChange=${(e) => onValue(e.currentTarget.value)}>
    ${!known && html`<option value=${value ?? ''}>${isEmpty(value) ? placeholder : value}</option>`}
    ${list.map((o) => html`<option key=${o.value} value=${o.value} disabled=${o.disabled}>${o.label}</option>`)}
  </select>`);
}

export function Choice({ label, value, onValue, options, hint, error, required, disabled, hideLabel, name, form }) {
  const group = useId();
  useOwnCheck(form, name, () => (required && isEmpty(value) ? 'Choose one.' : ''));
  return html`<fieldset class=${classes('choice', error && 'is-wrong')}>
    <legend class=${hideLabel ? 'unseen' : undefined}>${label}</legend>
    <div class="choices">${options.map(asOption).map((o) => html`<label key=${o.value} class="choice-one">
      <input type="radio" name=${name ?? group} value=${o.value} checked=${String(value ?? '') === String(o.value)} disabled=${disabled || o.disabled} onChange=${() => onValue(o.value)} />
      <span>${o.label}${o.note && html`<small>${o.note}</small>`}</span></label>`)}</div>
    ${hint && html`<p class="hint">${hint}</p>`}${error && html`<p class="error">${error}</p>`}
  </fieldset>`;
}

export function Checkbox({ label, value, onValue, hint, error, disabled, name }) {
  const id = useId();
  return html`<div class=${classes('check', error && 'is-wrong')}>
    <label for=${id}><input id=${id} name=${name} type="checkbox" checked=${Boolean(value)} disabled=${disabled} aria-describedby=${hint ? `${id}-hint` : undefined}
      onChange=${(e) => onValue(e.currentTarget.checked)} /><span>${label}</span></label>
    ${hint && html`<p class="hint" id=${`${id}-hint`}>${hint}</p>`}${error && html`<p class="error">${error}</p>`}
  </div>`;
}
