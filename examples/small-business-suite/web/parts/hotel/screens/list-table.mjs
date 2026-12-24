import { html, DataTable, Stack, Row, TextInput, CsvExport, matchOptions, useState } from '../../../shell/kit.mjs';
import { cellValue } from '../../../shell/csv.mjs';

/** A table with a search box, and a button that saves what is shown. file is the name of the spreadsheet. */
export function ListTable({ rows, columns, file, empty, tools, search = true, ...table }) {
  const [find, setFind] = useState('');
  const textOf = (row) => columns.map((c) => cellValue(c, row)).filter((x) => x !== null && x !== undefined).join(' ');
  const found = find.trim() ? matchOptions(rows.map((row, i) => ({ id: row.id ?? i, title: textOf(row), search: row.search, row })), find).map((o) => o.row) : rows;
  const bar = rows.length > 0 && (search || file || tools);
  return html`<${Stack}>
    ${bar && html`<${Row}>${search && html`<div style=${{ flex: '1 1 260px', maxWidth: '460px' }}><${TextInput} label="Search" hideLabel value=${find} onValue=${setFind} placeholder="Search this list" /></div>`}
      ${file && html`<${CsvExport} name=${file} columns=${columns} rows=${found} capped=${table.capped} />`}${tools}<//>`}
    <${DataTable} ...${table} columns=${columns} rows=${found} empty=${find ? { title: 'Nothing matches', body: 'Type less, or check the spelling.' } : empty} />
  <//>`;
}
