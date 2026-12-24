import { html, SheetTable, showDate } from '../../../shell/kit.mjs';
import { cellValue } from '../../../shell/csv.mjs';

const SIZES = [[7, 1], [9, 0.8], [11, 0.68], [12, 0.58], [Infinity, 0.52]];
const folded = { whiteSpace: 'normal' };
const narrow = (c) => ({ ...shortDay(c), title: html`<span style=${folded}>${c.title}</span>` });
const shortDay = (c) => (c.type === 'date' ? { ...c, type: 'text', value: (row) => showDate(cellValue(c, row), 'short') } : c);

/** A table for paper. The paper keeps its width, so the more columns there are, the smaller they are written. Wide ones also fold their titles and leave the year out of the dates. */
export function PaperTable({ columns, ...rest }) {
  const size = SIZES.find(([most]) => columns.length <= most)[1];
  return html`<div style=${{ fontSize: `${size}em` }}><${SheetTable} ...${rest} columns=${size < 1 ? columns.map(narrow) : columns} /></div>`;
}
