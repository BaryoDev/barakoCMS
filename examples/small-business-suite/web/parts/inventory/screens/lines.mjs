import { html, Button, Empty, checkMoney, checkQuantity } from '../../../shell/kit.mjs';
import { dec, isBlank } from '../commands/common.mjs';
import { useNarrow } from './common.mjs';

const TYPED = 'input:not([type="checkbox"], [type="radio"], [role="combobox"]):not(:disabled)';

/** Enter in a box goes to the next box of the list, as on a number pad. It never saves by accident. */
export function toNextBox(event) {
  const box = event.currentTarget ?? event.target;
  const boxes = [...(box.closest('[data-lines]')?.querySelectorAll(TYPED) ?? [])];
  boxes[boxes.indexOf(box) + 1]?.focus();
}

/** Puts the cursor in the first box of a line. */
export const focusLine = (key) => requestAnimationFrame(() => {
  const line = document.querySelector(`[data-line="${CSS.escape(key)}"]`);
  line?.scrollIntoView({ block: 'center' });
  line?.querySelector(TYPED)?.focus({ preventScroll: true });
});

const SPAN = { third: 2, half: 3, full: 6 };
const label = { color: 'var(--muted)', fontSize: '0.875rem' };
const shownColumns = (columns) => columns.filter(Boolean);

function Remove({ row, name, onRemove }) {
  return html`<${Button} quiet icon="trash" aria-label=${`Take off ${name}`} onClick=${() => onRemove(row)} />`;
}

function Cards({ columns, rows, rowKey, name, sub, detail, onRemove }) {
  return html`<ul style=${{ borderTop: '2px solid var(--sea)' }}>${rows.map((row) => html`<li key=${rowKey(row)} data-line=${rowKey(row)} style=${{ padding: '12px 0', borderBottom: '1px solid var(--line)' }}>
    <div style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'start', gap: '8px' }}><div style=${{ minWidth: 0 }}><strong>${name(row)}</strong>${sub?.(row) && html`<p class="hint">${sub(row)}</p>`}</div>${onRemove && html`<${Remove} row=${row} name=${name(row)} onRemove=${onRemove} />`}</div>
    <div style=${{ display: 'grid', gridTemplateColumns: 'repeat(6, minmax(0, 1fr))', gap: '8px', alignItems: 'end', marginTop: '6px' }}>
      ${columns.map((c) => html`<div key=${c.key} style=${{ gridColumn: `span ${SPAN[c.phone ?? 'third']}`, order: c.box ? 1 : c.last ? 2 : 0 }}><div style=${label} aria-hidden=${c.box ? 'true' : undefined}>${c.title}</div><div>${c.render(row)}</div></div>`)}
    </div>
    ${detail?.(row) && html`<div style=${{ marginTop: '8px' }}>${detail(row)}</div>`}
  </li>`)}</ul>`;
}

function Table({ title, columns, rows, rowKey, name, sub, detail, onRemove }) {
  const span = columns.length + (onRemove ? 2 : 1);
  const plain = { borderBottom: 0 };
  return html`<div class="table-scroll"><table>
    <caption class="unseen">${title}</caption>
    <thead><tr><th scope="col"><span class="head-text" style=${{ paddingLeft: 0 }}>Item</span></th>${columns.map((c) => html`<th key=${c.key} scope="col" class=${c.text ? '' : 'is-number'}><span class="head-text">${c.title}</span></th>`)}${onRemove && html`<th scope="col"><span class="unseen">Take off</span></th>`}</tr></thead>
    ${rows.map((row) => {
      const more = detail?.(row);
      return html`<tbody key=${rowKey(row)} data-line=${rowKey(row)}><tr>
        <th scope="row" style=${{ whiteSpace: 'normal', minWidth: '180px', ...(more && plain) }}>${name(row)}${sub?.(row) && html`<div class="hint" style=${{ fontWeight: 400 }}>${sub(row)}</div>`}</th>
        ${columns.map((c) => html`<td key=${c.key} class=${c.text ? '' : 'is-number'} style=${{ ...(c.box && { width: `${c.width ?? 140}px`, minWidth: `${c.width ?? 140}px`, padding: '6px 8px' }), ...(more && plain) }}>${c.render(row)}</td>`)}
        ${onRemove && html`<td style=${{ width: '56px', padding: '6px 0', ...(more && plain) }}><${Remove} row=${row} name=${name(row)} onRemove=${onRemove} /></td>`}
      </tr>${more && html`<tr><td colspan=${span} style=${{ paddingLeft: 0, paddingTop: 0, whiteSpace: 'normal' }}>${more}</td></tr>`}</tbody>`;
    })}
  </table></div>`;
}

/**
 * The lines of a paper that are typed into: a table at a desk, one block a line on a phone. columns: { key, title, render(row), box: it is typed into,
 * width, text: it is not a number, phone: third, half or full of the width, last: after the boxes on a phone }. name(row) and sub(row) say what the line is, detail(row) goes under it.
 */
export function LineList({ title, columns, rows, rowKey = (r) => r.key ?? r.id, empty, ...more }) {
  const narrow = useNarrow();
  if (rows.length === 0) return html`<${Empty} ...${empty ?? { title: 'No items yet' }} />`;
  const given = { title, columns: shownColumns(columns), rows, rowKey, ...more };
  return html`<div data-lines role="group" aria-label=${title}>${narrow ? html`<${Cards} ...${given} />` : html`<${Table} ...${given} />`}</div>`;
}

/** A form is kept narrow for reading. One that holds a list needs the room, and Narrow puts its other boxes back to the usual width. */
export const Wide = ({ children }) => html`<div ref=${(el) => el?.querySelector('form')?.style.setProperty('max-width', 'none')}>${children}</div>`;
export const Narrow = ({ children }) => html`<div style=${{ maxWidth: '720px' }}>${children}</div>`;

/** What a line comes to, by the same formula the server uses, with VAT put on top when a rate is given. Nothing while a number is missing or cannot be read. */
export function lineTotal(store, quantity, cost, off, vatOnTop = 0) {
  if (isBlank(quantity) || isBlank(cost) || checkQuantity(quantity) || checkMoney(cost) || checkMoney(off ?? '')) return '';
  return store.preview('receiptLine', { Qty: dec(quantity).toNumber(), UnitCost: dec(cost).toNumber(), AmountOff: isBlank(off) ? undefined : dec(off).toNumber(), PriceIncludesVat: !vatOnTop, VatRate: vatOnTop }).LineTotal;
}
