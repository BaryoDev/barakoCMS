import { html, CsvExport, DataTable, Row, Stack, TextInput, matchOptions, useKept } from '../../../shell/kit.mjs';
import { cellValue } from '../../../shell/csv.mjs';
import { useNarrow } from './common.mjs';

/** A table that leaves out the columns marked `desk` on a phone, where every column is a line of its own. Opening the row shows them. Those marked `inFile` are only for the spreadsheet. */
export function ShortTable({ columns, ...table }) {
  const narrow = useNarrow();
  return html`<${DataTable} phone="cards" ...${table} columns=${columns.filter((c) => !c.inFile && !(narrow && c.desk))} />`;
}

/** The same with a search box over every column, and a button that saves every column of what was found. */
export function List({ rows, columns, file, empty, ...table }) {
  const [find, setFind] = useKept(`find ${table.caption ?? file}`, '');
  const textOf = (row) => columns.map((c) => cellValue(c, row)).filter((x) => x !== null && x !== undefined).join(' ');
  const found = find.trim() ? matchOptions(rows.map((row, i) => ({ id: row.id ?? i, title: textOf(row), row })), find).map((o) => o.row) : rows;
  return html`<${Stack}>
    ${rows.length > 0 && html`<${Row}><div style=${{ flex: '1 1 260px', maxWidth: '460px' }}><${TextInput} label="Search" hideLabel value=${find} onValue=${setFind} placeholder="Search this list" /></div><${CsvExport} name=${file} columns=${columns} rows=${found} /><//>`}
    <${ShortTable} ...${table} columns=${columns} rows=${found} empty=${find ? { title: 'Nothing matches', body: 'Type less, or check the spelling.' } : empty} />
  <//>`;
}
