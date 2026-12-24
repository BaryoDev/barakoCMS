import {
  html, Screen, Stack, Row, Loading, DateRange, DateInput, Button, TextInput, DataTable, CsvExport, PrintSheet, SheetTable, SheetRows, Notice, KeyFigure, KeyFigures, useLoad, useState, showDate, money, isDay,
} from '../../../shell/kit.mjs';
import { cellValue } from '../../../shell/csv.mjs';

// The dates last looked at, so that going from one report to the next keeps them.
const kept = { range: null };

export function useRange(ctx) {
  const [range, setRange] = useState(kept.range ?? { from: `${ctx.businessDate.slice(0, 8)}01`, to: ctx.businessDate });
  return [range, (next) => { kept.range = next; setRange(next); }];
}

export const rangeText = ({ from, to }) => `${showDate(from)} to ${showDate(to)}`;
const isRange = ({ from, to }) => isDay(from) && isDay(to) && from <= to;

export const Signatures = ({ names }) => html`<div style=${{ display: 'flex', gap: '32px', marginTop: '56px' }}>${names.map((name) => html`<div key=${name} style=${{ flex: 1, borderTop: '1px solid #000', textAlign: 'center' }}>${name}</div>`)}</div>`;

/** Any paper of the books or the projects, under the name and address of the business. */
export function Paper({ store, ctx, name, title, number, onClose, children }) {
  const { value: business } = useLoad(async () => (await store.list('business'))[0]?.data ?? null, [store]);
  const head = { name: business?.Name ?? ctx.tenant.name, address: [business?.Address ?? ctx.tenant.address, business?.Phone].filter(Boolean).join(', ') };
  return html`<${PrintSheet} name=${name} open onClose=${onClose} size="A4" title=${title} number=${number} business=${head}>
    <${Stack}>${children}<p style=${{ textAlign: 'right', fontSize: '0.85em' }}>Printed by ${ctx.user.name}</p><//>
  <//>`;
}

export function searchRows(columns, rows, text) {
  const words = text.toLowerCase().split(/\s+/).filter(Boolean);
  if (words.length === 0) return rows;
  return rows.filter((row) => { const line = columns.map((c) => cellValue(c, row) ?? '').join(' ').toLowerCase(); return words.every((word) => line.includes(word)); });
}

const SEARCH_FROM = 8;

/** A table with a search box once it is long, and a button to save what is shown as a spreadsheet. */
export function ListTable({ file, columns, rows, empty, capped, ...table }) {
  const [find, setFind] = useState('');
  const found = searchRows(columns, rows, find);
  // A total given by the report is of every row, so while searching the table adds up what it shows.
  const shown = find ? columns.map((c) => (c.total !== undefined && c.total !== false ? { ...c, total: true } : c)) : columns;
  return html`<${Stack}>
    ${rows.length > 0 && html`<${Row} end>
      ${(rows.length >= SEARCH_FROM || find) && html`<div style=${{ flex: '1 1 240px', maxWidth: '420px', marginRight: 'auto' }}><${TextInput} label="Search" value=${find} onValue=${setFind} placeholder="Type any part" /></div>`}
      <${CsvExport} name=${file} columns=${shown} rows=${found} capped=${capped} />
    <//>`}
    <${DataTable} ...${table} columns=${shown} rows=${found} capped=${capped} empty=${find ? { title: 'Nothing matches', body: 'Type less, or check the spelling.' } : empty} />
  <//>`;
}

const figureText = (figure) => (figure.type === 'money' ? money(figure.value) : String(figure.value));

/**
 * One report: choose the days, see the figures, open a row, print or save.
 * by is 'range', 'date', or 'now' for what is only known as it stands. load({ from, to } or { date }) reads it again whenever `deps` change. figures(value) gives [{ label, value, type, note }]. columns(value) and rows(value) are the table.
 * children(value) stands in for the table, and paper(value) for what is printed, when one table is not enough. warning(value) is shown on screen and on paper.
 */
export function ReportPage({ store, ctx, title, sub, name, by = 'range', dayLabel = 'Day', load, deps = [], filters, figures, columns, rows = (v) => v.rows, warning, children, paper, main, more, printable = true, ...table }) {
  const [range, setRange] = useRange(ctx);
  const [date, setDate] = useState(ctx.businessDate);
  const [printing, setPrinting] = useState(false);
  const chosen = by === 'range' ? range : { date };
  const ready = by === 'range' ? isRange(range) : isDay(date);
  const read = useLoad(() => (ready ? load(chosen) : null), [store, JSON.stringify(chosen), ...deps]);
  const { value } = read;
  const top = (value && figures?.(value)) || [];
  const list = value && columns ? rows(value) : [];
  const said = value && warning?.(value);
  const file = `${name}-${by === 'range' ? `${range.from}-to-${range.to}` : date}`;
  const when = by === 'range' ? ['Dates', rangeText(range)] : ['As of', showDate(date)];
  return html`<${Screen} title=${title} sub=${sub} main=${main} more=${html`${more}${printable && html`<${Button} icon="print" disabled=${!value} onClick=${() => setPrinting(true)}>Print<//>`}`}>
    <${Stack}>
      ${by === 'range' && html`<${DateRange} value=${range} onValue=${setRange} label="Dates" />`}
      ${by === 'date' && html`<${DateInput} label=${dayLabel} buttons value=${date} onValue=${setDate} />`}
      ${filters}
    <//>
    <${Loading} of=${read}>${() => value && html`<${Stack}>
      ${said}
      ${top.length > 0 && html`<${KeyFigures} label=${title}>${top.map((figure) => html`<${KeyFigure} key=${figure.label} ...${figure} />`)}<//>`}
      ${children?.(value, { file })}
      ${columns && html`<${ListTable} ...${table} file=${file} caption=${title} columns=${columns(value)} rows=${list} capped=${value.capped} empty=${table.empty ?? { title: 'Nothing on these days', body: 'Choose other days to see more.' }} />`}
    <//>`}<//>
    ${printing && value && html`<${Paper} ...${{ store, ctx, name, title }} onClose=${() => setPrinting(false)}>
      <${SheetRows} rows=${[when, ...(paper ? [] : top.map((figure) => [figure.label, figureText(figure)]))]} />
      ${said}
      ${value.capped && html`<${Notice} tone="wait">This list was cut off. Choose fewer days.<//>`}
      ${paper ? paper(value) : html`<${SheetTable} columns=${columns(value)} rows=${list} totals=${!value.capped} />`}
    <//>`}
  <//>`;
}
