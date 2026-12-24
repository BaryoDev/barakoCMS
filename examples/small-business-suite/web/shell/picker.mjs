import { html, useState, useRef, useEffect, useMemo } from './ui.mjs';
import { useField, useSelectAll, isEmpty } from './fields.mjs';
import { classes } from './layout.mjs';
import { Icon } from './icons.mjs';

const MOST = 50;
const plain = (text) => String(text ?? '').toLowerCase();

/** Every word typed has to appear somewhere. An exact code comes first, then names that start with the text. */
export function matchOptions(options, text) {
  const query = plain(text).trim();
  if (!query) return options;
  const words = query.split(/\s+/);
  const rank = (o) => {
    if ([o.code, o.id, o.title].some((x) => plain(x) === query)) return 0;
    return plain(o.title).startsWith(query) ? 1 : 2;
  };
  return options
    .filter((o) => { const hay = plain([o.title, o.sub, o.code, o.search].join(' ')); return words.every((w) => hay.includes(w)); })
    .map((o, i) => ({ o, i, rank: rank(o) }))
    .sort((a, b) => a.rank - b.rank || a.i - b.i)
    .map((x) => x.o);
}

function useMatches({ options, find }, text, open) {
  const [state, setState] = useState({ text: null, rows: [], error: null });
  const turn = useRef(0);
  useEffect(() => {
    if (!find || !open) return;
    const mine = ++turn.current;
    // An answer that arrives after more was typed belongs to an older question.
    Promise.resolve().then(() => find(text)).then(
      (rows) => { if (mine === turn.current) setState({ text, rows, error: null }); },
      (error) => { if (mine === turn.current) setState({ text, rows: [], error }); },
    );
  }, [find, text, open]);
  const local = useMemo(() => (find ? [] : matchOptions(options ?? [], text)), [find, options, text]);
  return find ? { rows: state.rows, waiting: state.text !== text, error: state.error } : { rows: local, waiting: false, error: null };
}

export function SearchPicker(props) {
  const { value, onValue, options, find, picked, onPick, create, clearOnPick, placeholder = 'Type to search', disabled, autoFocus, inputRef, name } = props;
  const [text, setText] = useState(null);
  const [open, setOpen] = useState(false);
  const [at, setAt] = useState(0);
  const [last, setLast] = useState(null);
  const enterWaiting = useRef(false);
  const own = useRef(null);
  const box = inputRef ?? own;
  const popup = useRef(null);
  const all = useSelectAll();
  const { id, control, wrap } = useField({ missing: 'Choose one from the list.', ...props });

  const current = [picked, last, ...(options ?? [])].find((o) => o && o.id === value) ?? null;
  const shownText = text ?? (current?.title ?? '');
  const { rows: found, waiting, error } = useMatches({ options, find }, text ?? '', open);
  const rows = found.slice(0, MOST);
  const canCreate = create && (text ?? '').trim() !== '';
  const count = rows.length + (canCreate ? 1 : 0);
  const here = Math.min(at, Math.max(0, count - 1));

  const close = () => { setOpen(false); setText(null); enterWaiting.current = false; };
  const pick = (option) => {
    if (!option || option.disabled) return;
    setLast(option);
    onValue?.(clearOnPick ? '' : option.id);
    onPick?.(option);
    setText(clearOnPick ? '' : null);
    setAt(0);
    setOpen(false);
    enterWaiting.current = false;
  };
  const choose = (index) => {
    if (index < rows.length) return pick(rows[index]);
    if (canCreate) { const typed = text.trim(); close(); create.onCreate(typed); }
    return undefined;
  };
  useEffect(() => {
    // A scanner sends Enter before the list has answered.
    if (!waiting && enterWaiting.current) { enterWaiting.current = false; if (rows.length === 1 || rows[0]?.code === text) pick(rows[0]); }
  }, [waiting]);
  useEffect(() => { if (open) popup.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' }); }, [open, here]);

  const type = (event) => {
    const next = event.currentTarget.value;
    setText(next);
    setAt(0);
    setOpen(true);
    if (next === '' && !isEmpty(value)) onValue?.('');
  };
  const key = (event) => {
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      if (!open) { setOpen(true); return; }
      if (count) setAt((here + (event.key === 'ArrowDown' ? 1 : -1) + count) % count);
    } else if (event.key === 'Enter' && open) {
      event.preventDefault();
      if (waiting) enterWaiting.current = true;
      else choose(here);
    } else if (event.key === 'Escape' && open) {
      event.preventDefault();
      close();
    }
  };
  const row = (option, i, body) => html`<li key=${option?.id ?? 'new'} id=${`${id}-o${i}`} role="option" aria-selected=${i === here ? 'true' : 'false'} aria-disabled=${option?.disabled ? 'true' : undefined}
    onMouseDown=${(e) => e.preventDefault()} onClick=${() => choose(i)}>${body}</li>`;
  const told = waiting ? 'Looking...' : error ? 'The list could not be read. Check the connection and type again.' : count === 0 ? 'Nothing matches. Check the spelling or type less.' : '';

  return wrap(html`<div class="picker">
    <span class="picker-box"><${Icon} name="search" />
      <input ...${control} ref=${box} type="text" role="combobox" autocomplete="off" spellcheck="false" autofocus=${autoFocus} disabled=${disabled} placeholder=${placeholder}
        aria-expanded=${open ? 'true' : 'false'} aria-controls=${`${id}-list`} aria-autocomplete="list" aria-activedescendant=${open && count ? `${id}-o${here}` : undefined}
        value=${shownText} onInput=${type} onKeyDown=${key} onClick=${() => setOpen(true)} ...${all} onBlur=${close} />
    </span>
    ${open && html`<div class="picker-popup" ref=${popup}>
      <ul role="listbox" id=${`${id}-list`} aria-label=${props.label}>
        ${rows.map((o, i) => row(o, i, html`<span class="picker-main"><strong>${o.title}</strong>${o.sub && html`<small>${o.sub}</small>`}</span>${o.aside && html`<span class="picker-aside">${o.aside}</span>`}`))}
        ${canCreate && row(null, rows.length, html`<span class=${classes('picker-main', 'is-new')}><${Icon} name="plus" size=${18} /> ${create.label ?? 'Add'} "${text.trim()}"</span>`)}
      </ul>
      ${told && html`<p class="picker-told">${told}</p>`}
      ${found.length > MOST && html`<p class="picker-told">First ${MOST} of ${found.length}. Type more to narrow the list.</p>`}
    </div>`}
  </div>`);
}
