import { html, useEffect, useLayoutEffect, useRef, useState, useId } from './ui.mjs';
import { Button, classes } from './layout.mjs';
import { Layer, pushLayer, dropLayer } from './hotkeys.mjs';
import { ToastList, toasts } from './notices.mjs';
import { TextInput } from './fields.mjs';

const FIRST = ['[autofocus]', '[data-first]', '.dialog-body input:not([type=hidden])', '.dialog-body select', '.dialog-body textarea', '.dialog-foot .is-main', '.dialog-foot button'];

export function Dialog({ open, ...props }) {
  return open ? html`<${OpenDialog} ...${props} />` : null;
}

function OpenDialog({ title, onClose, footer, size = 'normal', children }) {
  const ref = useRef(null);
  const heading = useId();
  const [layer] = useState(pushLayer);
  const [since] = useState(() => Math.max(0, ...toasts.list().map((t) => t.id)));
  const close = useRef(onClose);
  close.current = onClose;

  useLayoutEffect(() => {
    const dialog = ref.current;
    const before = document.activeElement;
    dialog.showModal();
    const first = FIRST.map((what) => dialog.querySelector(what)).find(Boolean);
    (first ?? dialog).focus();
    return () => {
      dropLayer(layer);
      dialog.close();
      if (before?.isConnected) before.focus();
      else document.querySelector('.screen h1')?.focus();
    };
  }, []);

  const cancel = (event) => {
    if (event.target !== ref.current) return;
    event.preventDefault();
    close.current?.();
  };
  // Chrome closes a dialog on a second Escape without asking; taking the key here keeps that from happening behind Preact's back.
  const key = (event) => {
    if (event.key !== 'Escape' || event.defaultPrevented) return;
    event.preventDefault();
    event.stopPropagation();
    close.current?.();
  };

  return html`<dialog ref=${ref} class=${classes('dialog', `is-${size}`)} aria-labelledby=${heading} tabindex="-1" onCancel=${cancel} onKeyDown=${key}>
    <${Layer.Provider} value=${layer}>
      <header class="dialog-head"><h2 id=${heading}>${title}</h2><${Button} quiet icon="close" aria-label="Close" onClick=${() => close.current?.()} /></header>
      <div class="dialog-body">${children}</div>
      <${ToastList} since=${since} />
      ${footer && html`<footer class="dialog-foot">${footer}</footer>`}
    <//>
  </dialog>`;
}

export function ConfirmDialog({ open, title, body, confirmLabel = 'Yes, do it', cancelLabel = 'Go back', danger, reason, onConfirm, onClose, children }) {
  const [why, setWhy] = useState('');
  const [missing, setMissing] = useState(false);
  // Before the box is painted, so that nothing typed in it can be cleared.
  useLayoutEffect(() => { if (open) { setWhy(''); setMissing(false); } }, [open]);
  const box = useRef(null);
  const confirm = () => {
    if (reason && !why.trim()) { setMissing(true); box.current?.focus(); return; }
    onConfirm({ reason: why.trim() });
  };
  return html`<${Dialog} open=${open} title=${title} onClose=${onClose} size="small" footer=${html`
      <${Button} onClick=${onClose} data-first=${danger && !reason ? '' : undefined}>${cancelLabel}<//>
      <${Button} main=${!danger} danger=${danger} onClick=${confirm}>${confirmLabel}<//>`}>
    ${body && html`<p>${body}</p>`}${children}
    ${reason && html`<${TextInput} label=${reason === true ? 'Reason' : reason} value=${why} onValue=${setWhy} inputRef=${box} onEnter=${confirm} required
      error=${missing && !why.trim() ? 'Write a short reason. It is kept with the record.' : ''} />`}
  <//>`;
}

let askHost = null;

/** Resolves false when they said no, otherwise { reason }. */
export function askConfirm(question) {
  if (!askHost) return Promise.reject(new Error('No confirm host on the page.'));
  return new Promise((resolve) => askHost({ ...question, resolve }));
}
export const useConfirm = () => askConfirm;

export function ConfirmHost() {
  const [asked, setAsked] = useState(null);
  useEffect(() => { askHost = setAsked; return () => { askHost = null; }; }, []);
  const answer = (value) => { setAsked(null); asked.resolve(value); };
  if (!asked) return null;
  return html`<${ConfirmDialog} open ...${asked} onConfirm=${answer} onClose=${() => answer(false)} />`;
}
