import { dec } from '../engine/decimal.mjs';
import { stampOf } from './dates.mjs';

const NUMBER = /^-?\d+(\.\d+)?$/;

// A spreadsheet runs a cell that starts with one of these. A plain negative number is safe and has to stay a number.
export function csvCell(value) {
  let text = value === null || value === undefined ? '' : String(value);
  if (/^\s*[=+\-@]|^[\t\r\n]/.test(text) && !NUMBER.test(text)) text = `'${text}`;
  return /[",\r\n]/.test(text) || text !== text.trim() ? `"${text.replace(/"/g, '""')}"` : text;
}

export function readKey(row, key) {
  return String(key).split('.').reduce((at, part) => (at === null || at === undefined ? undefined : at[part]), row);
}

export const cellValue = (column, row) => (column.value ? column.value(row) : readKey(row, column.key));

function exportValue(column, row) {
  const value = cellValue(column, row);
  if (value === null || value === undefined || value === '') return '';
  if (column.type === 'money') return dec(value).toFixed(2);
  if (column.type === 'datetime') return stampOf(value) || value;
  return typeof value === 'object' && !value.toFixed ? JSON.stringify(value) : value;
}

export function toCsv(columns, rows) {
  const lines = [columns.map((c) => csvCell(c.title))];
  for (const row of rows) lines.push(columns.map((c) => csvCell(exportValue(c, row))));
  return lines.map((cells) => cells.join(',')).join('\r\n') + '\r\n';
}
