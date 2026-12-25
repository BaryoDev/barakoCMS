import { html, useRef, useState, useMemo, useLayoutEffect, Fragment } from './ui.mjs';
import { Dialog } from './dialog.mjs';
import { Button, Notice, classes } from './layout.mjs';
import { toasts } from './notices.mjs';
import { copyText, downloadText, framed, printNode } from './device.mjs';
import { toCsv, cellValue } from './csv.mjs';
import { showValue } from './show.mjs';
import { isNumeric, totalsOf } from './table.mjs';
import { showTime } from './dates.mjs';

export const NOT_A_RECEIPT = 'Not an official receipt';
const SIZES = ['A4', '80mm'];

/** Text to copy, for a place that allows neither printing nor saving a file. */
function CopyDialog({ open, title, intro, text, onClose }) {
  const area = useRef(null);
  const [said, setSaid] = useState('');
  const copy = async () => setSaid(await copyText(text, area.current) ? 'Copied. Paste it where you need it.' : 'The text is marked. Press Ctrl and C to copy it.');
  return html`<${Dialog} open=${open} title=${title} onClose=${() => { setSaid(''); onClose(); }} footer=${html`<${Button} main icon="copy" onClick=${copy}>Copy the text<//>`}>
    <p>${intro}</p>
    <textarea class="copy-area" readonly rows="10" ref=${area} aria-label="Text to copy" value=${text}></textarea>
    <p role="status">${said}</p>
  <//>`;
}

// The line sits in the table foot, which a printer repeats on every page. It takes no prop on purpose: these papers must never pass for a receipt.
function Sheet({ name, size, title, number, business, printedAt, children }) {
  return html`<div class=${`sheet is-${size}`} data-print=${name}><table role="presentation">
    <thead><tr><td><header class="sheet-head">
      ${business?.name && html`<strong>${business.name}</strong>`}${business?.address && html`<span>${business.address}</span>`}
      <h2>${title}</h2>${number && html`<span>${number}</span>`}
    </header></td></tr></thead>
    <tbody><tr><td class="sheet-body">${children}</td></tr></tbody>
    <tfoot><tr><td><footer class="sheet-foot"><strong>${NOT_A_RECEIPT}</strong><span>Printed ${showTime(printedAt)}</span></footer></td></tr></tfoot>
  </table></div>`;
}

/** How far the paper has to shrink to be seen whole in the box. 1 when it fits. */
function useFit(open) {
  const holder = useRef(null);
  const [fit, setFit] = useState(1);
  useLayoutEffect(() => {
    const box = holder.current;
    if (!open || !box) return undefined;
    const measure = () => {
      const sheet = box.firstElementChild;
      const set = sheet.style.getPropertyValue('--fit');
      sheet.style.setProperty('--fit', 1);
      const { paddingLeft, paddingRight } = getComputedStyle(box);
      const room = box.clientWidth - parseFloat(paddingLeft) - parseFloat(paddingRight);
      const needed = Math.max(sheet.offsetWidth, sheet.scrollWidth);
      sheet.style.setProperty('--fit', set);
      setFit(Math.min(1, Math.floor((room / needed) * 1000) / 1000));
    };
    measure();
    const watch = new ResizeObserver(measure);
    watch.observe(box);
    return () => watch.disconnect();
  }, [open]);
  return [holder, fit];
}

export function PrintSheet({ open, onClose, name, size = 'A4', title, number, business, children }) {
  const paper = SIZES.includes(size) ? size : 'A4';
  const [holder, fit] = useFit(open);
  const [large, setLarge] = useState(false);
  const [text, setText] = useState(null);
  const at = useMemo(() => new Date(), [open]);
  const [refused, setRefused] = useState(false);
  const blocked = framed() || refused;
  const print = () => setRefused(!printNode(holder.current.firstElementChild, paper));
  useLayoutEffect(() => { holder.current?.firstElementChild.style.setProperty('--fit', large ? 1 : fit); });
  return html`<${Fragment}>
    <${Dialog} open=${open} title=${`Print: ${title}`} size="large" onClose=${onClose} footer=${html`
        <${Button} main=${blocked} icon="copy" onClick=${() => setText(holder.current.innerText)}>Copy as text<//>
        ${!blocked && html`<${Button} main icon="print" hotkey="Ctrl+P" onClick=${print}>Print<//>`}`}>
      ${blocked && html`<${Notice} tone="info" title="This page may not print from here">This is how the paper will look. Copy the text, or open the suite on its own address to print.<//>`}
      ${fit < 0.9 && html`<div class="sheet-tools"><${Button} onClick=${() => setLarge(!large)}>${large ? 'Show the whole width' : 'Show it larger'}<//></div>`}
      <div class="sheet-holder" ref=${holder} tabindex=${large ? 0 : undefined} role="group" aria-label="Preview of the paper"><${Sheet} ...${{ name, size: paper, title, number, business, printedAt: at }}>${children}<//></div>
    <//>
    <${CopyDialog} open=${text !== null} title="Copy as text" intro=${`${title}, as plain text.`} text=${text ?? ''} onClose=${() => setText(null)} />
  <//>`;
}

/** rows: [label, amount, 'strong' or 'note'] */
export function SheetRows({ rows }) {
  return html`<table class="sheet-rows"><tbody>${rows.filter(Boolean).map(([label, amount, look]) => html`<tr class=${look ? `is-${look}` : ''}><td colspan=${amount === undefined ? 2 : 1}>${label}</td>${amount !== undefined && html`<td>${amount}</td>`}</tr>`)}</tbody></table>`;
}

const CODE = /(-?PHP [\d,.]*\d|(?<![\w-])(?=[A-Z-]*\d)[A-Z\d]+(?:-[A-Z\d]+)+(?![\w-]))/;

/** A code or an amount inside a text stays on one line, or nobody can read it out or look it up. */
export const unbroken = (text) => (CODE.test(text) ? text.split(CODE).map((part, i) => (i % 2 ? html`<span class="is-nowrap">${part}</span>` : part)) : text);

export function SheetTable({ columns, rows, totals = true }) {
  const added = totals ? totalsOf(columns, rows) : {};
  const look = (c) => classes(isNumeric(c) && 'is-number', (c.nowrap || c.type === 'date') && 'is-nowrap');
  return html`<table class="sheet-table">
    <thead><tr>${columns.map((c) => html`<th class=${look(c)}>${c.title}</th>`)}</tr></thead>
    <tbody>${rows.map((row) => html`<tr>${columns.map((c) => html`<td class=${look(c)}>${unbroken(showValue(cellValue(c, row), c.type))}</td>`)}</tr>`)}</tbody>
    ${Object.keys(added).length > 0 && html`<tfoot><tr>${columns.map((c, i) => html`<td class=${look(c)}>${added[c.key] === undefined ? (i === 0 ? 'Total' : '') : showValue(added[c.key], c.type)}</td>`)}</tr></tfoot>`}
  </table>`;
}

export function CsvExport({ name, columns, rows, label = 'Save as spreadsheet', capped }) {
  const [text, setText] = useState(null);
  const file = `${name}.csv`;
  const save = () => {
    const csv = toCsv(columns.filter((c) => c.title), rows);
    if (!downloadText(file, csv)) { setText(csv); return; }
    toasts.good({ title: `${file} saved with ${rows.length} ${rows.length === 1 ? 'row' : 'rows'}`, detail: `${capped ? 'The list was cut off, so the file is not complete. ' : ''}Look in Downloads on this device.` });
  };
  return html`<${Fragment}>
    <${Button} icon="download" disabled=${rows.length === 0} onClick=${save}>${label}<//>
    <${CopyDialog} open=${text !== null} title=${file} intro="This page may not save files. Copy the text and paste it into a spreadsheet." text=${text ?? ''} onClose=${() => setText(null)} />
  <//>`;
}
