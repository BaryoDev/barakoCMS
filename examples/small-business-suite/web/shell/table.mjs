import { html, useMemo, useId } from './ui.mjs';
import { dec } from '../engine/decimal.mjs';
import { Button, Empty, Notice, classes } from './layout.mjs';
import { Icon } from './icons.mjs';
import { cellValue } from './csv.mjs';
import { sum } from './numbers.mjs';
import { showValue } from './show.mjs';
import { useKept } from './kept.mjs';

export const PAGE = 300;
const NUMERIC = ['money', 'qty', 'number'];
export const isNumeric = (column) => NUMERIC.includes(column.type);
const blank = (x) => x === null || x === undefined || x === '';

function compare(a, b, numeric) {
  if (numeric) return dec(a).cmp(dec(b));
  return String(a).localeCompare(String(b), 'en', { numeric: true, sensitivity: 'base' });
}

/** sort is a column key, with a minus in front for largest first. Rows without a value always come last. */
export function sortRows(rows, columns, sort) {
  if (!sort) return rows;
  const down = sort.startsWith('-');
  const column = columns.find((c) => c.key === sort.replace(/^-/, ''));
  if (!column) return rows;
  return rows
    .map((row, i) => ({ row, i, value: cellValue(column, row) }))
    .sort((a, b) => {
      if (blank(a.value) || blank(b.value)) return blank(a.value) - blank(b.value) || a.i - b.i;
      return (down ? -1 : 1) * compare(a.value, b.value, isNumeric(column)) || a.i - b.i;
    })
    .map((x) => x.row);
}

export function totalsOf(columns, rows) {
  const out = {};
  for (const column of columns) {
    if (column.total === true) out[column.key] = sum(rows.map((row) => cellValue(column, row)));
    else if (!blank(column.total) && column.total !== false) out[column.key] = column.total;
  }
  return out;
}

const show = (column, row) => (column.render ? column.render(row) : showValue(cellValue(column, row), column.type));

function Head({ columns, sort, setSort }) {
  return html`<thead role="rowgroup"><tr role="row">${columns.map((c) => {
    const now = sort === c.key ? 'ascending' : sort === `-${c.key}` ? 'descending' : 'none';
    const next = now === 'ascending' ? `-${c.key}` : c.key;
    return html`<th key=${c.key} role="columnheader" scope="col" class=${isNumeric(c) ? 'is-number' : ''} aria-sort=${c.sort === false ? undefined : now}>
      ${c.sort === false ? html`<span class="head-text">${c.title}</span>` : html`<button type="button" onClick=${() => setSort(next)}>${c.title}<${Icon} name=${now === 'descending' ? 'down' : 'up'} size=${14} /></button>`}
    </th>`;
  })}</tr></thead>`;
}

function Pager({ page, pages, from, to, count, setPage }) {
  return html`<nav class="pager" aria-label="Pages">
    <span>Rows ${from + 1} to ${to} of ${count}</span>
    <${Button} icon="left" disabled=${page === 0} onClick=${() => setPage(page - 1)}>Earlier rows<//>
    <${Button} icon="right" disabled=${page === pages - 1} onClick=${() => setPage(page + 1)}>Later rows<//>
  </nav>`;
}

const ORDERS = { date: ['earliest first', 'latest first'], number: ['smallest first', 'largest first'], text: ['A to Z', 'Z to A'] };
export const orderWords = (column) => ORDERS[/^date/.test(column.type) ? 'date' : isNumeric(column) ? 'number' : 'text'];

export function DataTable({ columns, rows, rowKey, caption, onOpen, openLabel = 'Open', sort: firstSort = '', empty, capped, phone, pageSize = PAGE, rowTone }) {
  const [sort, setSort] = useKept(`sort ${caption}`, firstSort);
  const [wanted, setPage] = useKept(`page ${caption}`, 0);
  const base = useId();
  const sorted = useMemo(() => sortRows(rows, columns, sort), [rows, columns, sort]);
  const totals = useMemo(() => (capped ? {} : totalsOf(columns, rows)), [rows, columns, capped]);
  if (rows.length === 0) return html`<${Empty} ...${empty ?? { title: 'Nothing to show' }} />`;

  const pages = Math.ceil(rows.length / pageSize);
  const page = Math.min(wanted, pages - 1);
  const from = page * pageSize;
  const shown = sorted.slice(from, from + pageSize);
  const layout = phone ?? (columns.length > 3 ? 'cards' : 'scroll');
  const hasTotals = Object.keys(totals).length > 0;
  const reorder = (next) => { setSort(next); setPage(0); };
  const press = (row) => (event) => { if (!event.target.closest('button, a, input, select, label') && !String(getSelection())) onOpen(row); };
  const key = (row, i) => (rowKey ? rowKey(row) : row.id ?? i);

  return html`<div class=${`table-block phone-${layout}`}>
    ${capped && html`<${Notice} tone="wait" title=${`Only the newest ${rows.length} are here`}>${typeof capped === 'string' ? capped : 'There are older ones.'} Totals are left out, because they would be wrong.<//>`}
    ${layout === 'cards' && html`<label class="sort-by">Sort by <select value=${sort} onChange=${(e) => reorder(e.currentTarget.value)}>
      ${!firstSort && html`<option value="">As listed</option>`}
      ${columns.filter((c) => c.sort !== false).flatMap((c) => ['', '-'].map((way, i) => html`<option value=${`${way}${c.key}`}>${c.title}, ${orderWords(c)[i]}</option>`))}
    </select></label>`}
    <div class="table-scroll" tabindex="0" role="region" aria-labelledby=${`${base}-c`}>
      <table role="table">
        <caption id=${`${base}-c`} class="unseen">${caption ?? 'List'}</caption>
        <${Head} columns=${columns} sort=${sort} setSort=${reorder} />
        <tbody role="rowgroup">${shown.map((row, i) => html`<tr key=${key(row, i)} role="row" class=${classes(onOpen && 'can-open', rowTone?.(row) && `tone-${rowTone(row)}`)} onClick=${onOpen ? press(row) : undefined}>
          ${columns.map((c, n) => {
            const look = classes(isNumeric(c) && 'is-number', c.wrap && 'is-wrap');
            const body = show(c, row);
            if (n > 0) return html`<td key=${c.key} role="cell" data-label=${c.title} class=${look}>${body}</td>`;
            return html`<th key=${c.key} role="rowheader" scope="row" data-label=${c.title} class=${look}>${onOpen
              ? html`<button type="button" class="row-open" aria-label=${typeof body === 'string' ? `${openLabel} ${body}` : openLabel} onClick=${() => onOpen(row)}>${body}</button>` : body}</th>`;
          })}
        </tr>`)}</tbody>
        ${hasTotals && html`<tfoot role="rowgroup"><tr role="row">${columns.map((c, n) => {
          const value = totals[c.key];
          const text = value === undefined ? '' : showValue(value, c.type);
          return n === 0
            ? html`<th role="rowheader" scope="row" class=${isNumeric(c) ? 'is-number' : ''}>${text || (pages > 1 ? `Total of all ${rows.length}` : 'Total')}</th>`
            : html`<td role="cell" data-label=${text ? c.title : undefined} class=${classes(isNumeric(c) && 'is-number', !text && 'is-blank')}>${text}</td>`;
        })}</tr></tfoot>`}
      </table>
    </div>
    ${pages > 1 && html`<${Pager} page=${page} pages=${pages} from=${from} to=${from + shown.length} count=${rows.length} setPage=${setPage} />`}
  </div>`;
}
