import { html, SheetTable } from '../../../shell/kit.mjs';
import { cellValue } from '../../../shell/csv.mjs';
import { dayText } from './common.mjs';

const SIZES = [[7, 1], [9, 0.8], [11, 0.68], [12, 0.58], [Infinity, 0.52]];
const folded = { whiteSpace: 'normal' };
const narrow = (c) => ({ ...shortDay(c), title: html`<span style=${folded}>${c.title}</span>` });
const shortDay = (c) => (c.type === 'date' ? { ...c, type: 'text', nowrap: true, value: (row) => dayText(cellValue(c, row)) } : c);

/** A table for paper. The paper keeps its width, so the more columns there are, the smaller they are written. Wide ones also fold their titles and say the year only when it is not this one. */
export function PaperTable({ columns, ...rest }) {
  // A long number that may not fold says how many columns it is worth
  const width = columns.reduce((all, c) => all + (c.paperWidth ?? 1), 0);
  const size = SIZES.find(([most]) => width <= most)[1];
  return html`<div style=${{ fontSize: `${size}em` }}><${SheetTable} ...${rest} columns=${size < 1 ? columns.map(narrow) : columns} /></div>`;
}
