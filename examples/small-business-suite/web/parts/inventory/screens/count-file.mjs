import { html, Button, DataTable, Dialog, Notice, Stack, StatusTag, checkQuantity, dec, qty, useState } from '../../../shell/kit.mjs';
import { readCsv } from '../../hotel/screens/csv-read.mjs';
import { plural } from './common.mjs';

const low = (x) => String(x ?? '').trim().toLowerCase();

/** What each row of a count file means: a code or barcode, then how many. A barcode of a box counts as what the box contains. An item in the file twice is added up. */
export function planCount(text, items, units) {
  const known = new Map();
  for (const item of items) for (const key of [item.Code, item.Barcode]) if (key) known.set(low(key), { item, factor: 1 });
  for (const unit of units) if (unit.Barcode) known.set(low(unit.Barcode), { item: items.find((i) => i.id === unit.Item), factor: unit.Factor });
  const found = new Map();
  const rows = readCsv(text).map((cells, i) => ({ line: i + 1, code: (cells[0] ?? '').trim(), count: (cells[1] ?? '').trim() })).filter((r) => r.code || r.count);
  const isHead = rows.length > 0 && !known.has(low(rows[0].code)) && checkQuantity(rows[0].count, { places: 4 });
  const read = (isHead ? rows.slice(1) : rows).map((row) => {
    const match = known.get(low(row.code));
    if (!match?.item) return { ...row, does: 'Not found', why: 'No item has this code' };
    if (row.count === '' || checkQuantity(row.count, { places: 4 })) return { ...row, name: match.item.Name, does: 'Not read', why: 'How many is not a number' };
    const before = found.get(match.item.id);
    found.set(match.item.id, (before ?? dec(0)).add(dec(row.count).mul(match.factor)));
    return { ...row, name: match.item.Name, does: before ? 'Added' : 'Taken', why: before ? 'In the file more than once, added up' : match.factor === 1 ? '' : `1 contains ${qty(match.factor)} ${match.item.Unit}` };
  });
  return { rows: read.map((row) => ({ ...row, id: row.line })), found: [...found].map(([item, counted]) => ({ item, counted: counted.toString() })), refused: read.filter((row) => row.does.startsWith('Not')).length };
}
const TONES = { Taken: 'good', Added: 'wait', 'Not found': 'bad', 'Not read': 'bad' };

export function CountFile({ items, units, onLoad, onClose }) {
  const [plan, setPlan] = useState(null);
  const read = async (event) => { const [file] = event.currentTarget.files; if (file) setPlan(planCount(await file.text(), items, units)); };
  const take = () => { onLoad(plan.found); onClose(); };
  return html`<${Dialog} open size="large" title="Load a count from a file" onClose=${onClose} footer=${html`<${Button} main disabled=${!plan?.found.length} onClick=${take}>${plan?.found.length ? `Fill in ${plural(plan.found.length, 'item')}` : 'Fill in the count'}<//><${Button} onClick=${onClose}>Cancel<//>`}><${Stack}>
    <p>Choose a CSV file, for example from a barcode reader. Each row holds a code or barcode, then how many.</p>
    <label>File <input type="file" accept=".csv,.txt,text/csv,text/plain" onChange=${read} /></label>
    ${plan && html`<${Notice} live tone=${plan.refused ? 'wait' : 'info'} title=${`${plural(plan.found.length, 'item')} found, ${plural(plan.refused, 'row')} left out`}>Nothing is saved yet. You can still change the numbers on the screen.<//>
      <${DataTable} caption="Rows of the file" rows=${plan.rows} columns=${[{ key: 'line', title: 'Row', type: 'number' }, { key: 'code', title: 'Code' }, { key: 'name', title: 'Item' }, { key: 'count', title: 'How many' }, { key: 'does', title: 'What happens', render: (r) => html`<${StatusTag} tone=${TONES[r.does]}>${r.does}<//>` }, { key: 'why', title: 'Why', wrap: true }]} />`}
  <//><//>`;
}
