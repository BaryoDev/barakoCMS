import { html, useState, useRef, useMemo, useEffect, useCallback } from './ui.mjs';
import { Button, Notice } from './layout.mjs';
import { errorText } from './errors.mjs';
import { showTime } from './dates.mjs';
import { drafts } from './session.mjs';
import { toasts } from './notices.mjs';

const problems = (list) => Object.fromEntries(Object.entries(list ?? {}).filter(([, message]) => message));

export function useForm({ draft = null, initial = {}, check, submit, after = 'clear' }) {
  const kept = useMemo(() => (draft ? drafts.load(draft) : null), [draft]);
  const [values, setValues] = useState(() => ({ ...initial, ...kept?.values }));
  const [errors, setErrors] = useState({});
  const [failure, setFailure] = useState(null);
  const [busy, setBusy] = useState(false);
  const [dirty, setDirty] = useState(Boolean(kept));
  const [restored, setRestored] = useState(kept?.at ?? null);
  // The part of a form its fields hold on to: it stays the same object for as long as the form is on screen.
  const core = useRef({ checks: new Map(), element: null, going: false }).current;
  const latest = useRef({});
  latest.current = { values, initial, check, submit, draft };

  const put = (next) => { latest.current.values = next; setValues(next); };
  const set = useCallback((patch) => {
    const { values: now, draft: id } = latest.current;
    const next = { ...now, ...(typeof patch === 'function' ? patch(now) : patch) };
    put(next);
    setDirty(true);
    setErrors((old) => problems(Object.fromEntries(Object.entries(old).filter(([key]) => next[key] === now[key]))));
    if (id) drafts.save(id, next);
  }, []);
  const reset = useCallback((next) => {
    put({ ...latest.current.initial, ...next });
    setErrors({});
    setFailure(null);
    setDirty(false);
    setRestored(null);
    if (latest.current.draft) drafts.clear(latest.current.draft);
  }, []);

  const showProblems = (found) => {
    setErrors(found);
    const boxes = [...(core.element?.querySelectorAll('[name]') ?? [])];
    boxes.find((box) => found[box.name])?.focus();
  };

  const send = useCallback(async () => {
    if (core.going) return undefined;
    const { values: sent, check: test } = latest.current;
    const own = Object.fromEntries([...core.checks].map(([name, fn]) => [name, fn()]));
    const found = { ...problems(own), ...problems(test?.(sent)) };
    setFailure(null);
    showProblems(found);
    if (Object.keys(found).length) return undefined;
    core.going = true;
    setBusy(true);
    try {
      const result = await latest.current.submit(sent);
      // Anything typed while it was saving belongs to the next entry.
      const typedSince = latest.current.values !== sent;
      if (!typedSince && after === 'clear') reset();
      else if (!typedSince) { setDirty(false); setRestored(null); if (latest.current.draft) drafts.clear(latest.current.draft); }
      return result ?? true;
    } catch (error) {
      // A command names the field it is about, so the message can stand beside it.
      if (error?.field && Object.hasOwn(sent, error.field)) showProblems({ [error.field]: error.message });
      else setFailure(errorText(error));
      return undefined;
    } finally {
      core.going = false;
      setBusy(false);
    }
  }, [after]);

  const field = (name) => ({ name, form: core, value: values[name], error: errors[name], onValue: (next) => set({ [name]: next }) });
  return { values, set, reset, field, errors, failure, busy, dirty, restored, submit: send, core };
}

export function Form({ form, submitLabel = 'Save', hotkey, onCancel, cancelLabel = 'Cancel', more, big, children }) {
  const send = (event) => { event.preventDefault(); form.submit(); };
  const wrong = Object.keys(form.errors).length;
  return html`<form class="form" novalidate onSubmit=${send} ref=${(el) => { form.core.element = el; }}>
    ${form.restored && html`<${Notice} tone="info" title=${`Kept from ${showTime(form.restored)}`}
      action=${html`<${Button} quiet icon="undo" onClick=${() => form.reset()}>Start again<//>`}>You had not saved this yet. Carry on, or start again.<//>`}
    ${children}
    ${wrong > 0 && html`<${Notice} tone="bad" live title=${wrong === 1 ? 'One thing to correct' : `${wrong} things to correct`}>Nothing is saved yet. Look for the message beside the field.<//>`}
    ${form.failure && html`<${Notice} tone="bad" live title=${form.failure.title}>${[form.failure.detail, form.failure.todo].filter(Boolean).join(' ')}<//>`}
    <div class="form-actions">
      <${Button} main big=${big} type="submit" busy=${form.busy} hotkey=${hotkey}>${submitLabel}<//>
      ${onCancel && html`<${Button} big=${big} onClick=${onCancel}>${cancelLabel}<//>`}${more}
    </div>
  </form>`;
}

export function useAction() {
  const [busy, setBusy] = useState(false);
  const going = useRef(false);
  const go = useCallback(async (work) => {
    if (going.current) return undefined;
    going.current = true;
    setBusy(true);
    try { return await work(); } catch (error) { toasts.bad(error); return undefined; } finally { going.current = false; setBusy(false); }
  }, []);
  return { busy, go };
}

export function useLoad(load, deps = []) {
  const [state, setState] = useState({ value: null, loading: true, error: null });
  const [turn, setTurn] = useState(0);
  const newest = useRef(0);
  const busy = useRef(false);
  const missed = useRef(false);
  const reload = useCallback(() => setTurn((n) => n + 1), []);
  useEffect(() => {
    const mine = ++newest.current;
    busy.current = true;
    missed.current = false;
    setState((old) => ({ ...old, loading: true }));
    const ended = (next) => {
      if (mine !== newest.current) return;
      busy.current = false;
      setState(next);
      if (missed.current) reload();
    };
    Promise.resolve().then(load).then((value) => ended({ value, loading: false, error: null }), (error) => ended((old) => ({ value: old.value, loading: false, error })));
  }, [...deps, turn]);
  useEffect(() => () => { newest.current = -1; }, []);
  const store = deps.find((d) => typeof d?.on === 'function');
  useEffect(() => {
    if (!store) return undefined;
    // A change during a read is answered by one more read after it, however many changes there were.
    const changed = () => { if (busy.current) missed.current = true; else reload(); };
    const off = store.on('change', changed);
    return () => (typeof off === 'function' ? off() : store.off?.('change', changed));
  }, [store]);
  return { ...state, reload };
}

export function useList(store, type, query = {}) {
  const { value, loading, error, reload } = useLoad(() => store.list(type, query), [store, type, JSON.stringify(query)]);
  return { rows: value ?? [], loading: loading && value === null, error, reload };
}

export function Loading({ of, children }) {
  const { error, reload, loading } = of;
  const first = loading && (of.value === null || of.value === undefined);
  if (error) {
    const said = errorText(error);
    return html`<${Notice} tone="bad" live title=${`This could not be read. ${said.title}`} action=${reload && html`<${Button} onClick=${reload}>Try again<//>`}>${said.detail}<//>`;
  }
  if (first) return html`<p class="waiting" role="status">Getting the list...</p>`;
  return typeof children === 'function' ? children(of) : children;
}
