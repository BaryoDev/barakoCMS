import { html, Dialog, Stack, Button, Choice, Notice, DataTable, StatusTag, useAction, useState, useToast } from '../../../shell/kit.mjs';
import { addItem } from '../../inventory/commands.mjs';
import { plural } from './common.mjs';
import { readCsv } from './csv-read.mjs';
import { number } from './item-price.mjs';
import { priceNote } from './notes.mjs';
import { saveEntry } from './setup-list.mjs';

const low = (x) => String(x ?? '').trim().toLowerCase();
const yes = (x) => ['yes', 'y', 'true', '1'].includes(low(x));
const NAMES = { Code: ['code'], Name: ['item', 'name'], Barcode: ['barcode'], Category: ['category'], Kind: ['kind'], Unit: ['unit'], Cost: ['cost'], Price: ['price'], DiscountEligible: ['senior and pwd', 'discount'] };

/** Tells for each row of the file what would happen, before anything is saved. */
export function planRows(text, items, categories) {
  const [head = [], ...rows] = readCsv(text);
  const at = Object.fromEntries(Object.entries(NAMES).map(([field, titles]) => [field, head.findIndex((h) => titles.includes(low(h)))]));
  if (at.Code < 0 || at.Name < 0) return { problem: 'The first row must hold the column names, with at least Code and Item.', rows: [] };
  const known = new Map(items.map((i) => [low(i.Code), i]));
  const barcodes = new Map(items.filter((i) => i.Barcode).map((i) => [low(i.Barcode), low(i.Code)]));
  const seen = new Set();
  return { rows: rows.filter((r) => r.some((c) => c.trim())).map((cells, i) => planOne(cells, i + 2, { at, known, barcodes, seen, categories })) };
}

function planOne(cells, line, { at, known, barcodes, seen, categories }) {
  const got = Object.fromEntries(Object.entries(at).filter(([, n]) => n >= 0).map(([field, n]) => [field, (cells[n] ?? '').trim()]));
  const item = known.get(low(got.Code));
  const category = categories.find((c) => low(c.Name) === low(got.Category));
  const refuse = !got.Code ? 'No code' : !got.Name ? 'No name' : seen.has(low(got.Code)) ? 'This code is in the file twice'
    : ['Cost', 'Price'].find((f) => got[f] && !(number(got[f])?.cmp(0) >= 0)) ? 'The cost or price is not a number'
      : got.Kind && !['goods', 'service', 'material'].includes(low(got.Kind)) ? 'The kind must be Goods, Service or Material'
        : got.Category && !category ? `There is no category ${got.Category}`
          : got.Barcode && (barcodes.get(low(got.Barcode)) ?? low(got.Code)) !== low(got.Code) ? 'Another item has this barcode' : '';
  seen.add(low(got.Code));
  if (!refuse && got.Barcode) barcodes.set(low(got.Barcode), low(got.Code));
  const data = {
    Code: item?.Code ?? got.Code, Name: got.Name, Barcode: got.Barcode, Category: category?.id, Kind: got.Kind && got.Kind[0].toUpperCase() + got.Kind.slice(1).toLowerCase(), Unit: got.Unit,
    Cost: number(got.Cost)?.toNumber(), Price: number(got.Price)?.toNumber(), ...(got.DiscountEligible ? { DiscountEligible: yes(got.DiscountEligible) } : {}),
  };
  const filled = Object.fromEntries(Object.entries(data).filter(([, x]) => x !== undefined && x !== ''));
  const changed = item && Object.keys(filled).some((f) => String(filled[f]) !== String(item[f] ?? ''));
  return { id: line, line, Code: got.Code, Name: got.Name, data: filled, item, does: refuse ? 'Refused' : !item ? 'New' : changed ? 'Changed' : 'Same', why: refuse };
}

const TONES = { New: 'good', Changed: 'info', Refused: 'bad', Same: 'neutral' };
const count = (rows, does) => rows.filter((r) => r.does === does).length;

export function LoadItems({ store, ctx, run, items, lists, onClose }) {
  const toast = useToast();
  const act = useAction();
  const [plan, setPlan] = useState(null);
  const [change, setChange] = useState('yes');
  const read = async (event) => { const [file] = event.currentTarget.files; if (file) setPlan(planRows(await file.text(), items, lists.itemCategory)); };
  const wanted = (plan?.rows ?? []).filter((r) => r.does === 'New' || (r.does === 'Changed' && change === 'yes'));
  const load = () => act.go(async () => {
    let done = 0;
    try {
      for (const { item, data } of wanted) {
        if (item) {
          await saveEntry(store, ctx, 'item', await store.get(item.id), data);
          if (data.Price !== undefined) await priceNote(store, ctx, { subject: `${data.Code} ${data.Name}`, id: item.id, from: item.Price, to: data.Price });
        } else await run(addItem, { code: data.Code, name: data.Name, barcode: data.Barcode, category: data.Category, kind: data.Kind ?? 'Goods', unit: data.Unit ?? 'piece', cost: data.Cost, price: data.Price, discountEligible: data.DiscountEligible });
        done++;
      }
      toast.good({ title: `${plural(done, 'item')} loaded` });
      onClose();
    } catch (error) {
      toast.bad(error);
      if (done > 0) toast.info({ title: `${done} of ${wanted.length} items were loaded before that`, detail: 'Load the same file again to go on. Those already in are not added twice.' });
      onClose();
    }
  });
  return html`<${Dialog} open size="large" title="Load items from a file" onClose=${onClose} footer=${html`<${Button} main busy=${act.busy} disabled=${wanted.length === 0} onClick=${load}>${wanted.length > 0 ? `Load ${plural(wanted.length, 'item')}` : 'Load the items'}<//><${Button} onClick=${onClose}>Cancel<//>`}><${Stack}>
    <p>Choose a file saved from a spreadsheet as CSV. The first row holds the names of the columns: Code, Item, Barcode, Category, Kind, Unit, Cost, Price. The file saved from the item list works too.</p>
    <label>File <input type="file" accept=".csv,text/csv" onChange=${read} /></label>
    ${plan?.problem && html`<${Notice} tone="bad" live title=${plan.problem} />`}
    ${plan && !plan.problem && html`
      <${Notice} tone=${count(plan.rows, 'Refused') > 0 ? 'wait' : 'info'} title=${`${count(plan.rows, 'New')} new, ${count(plan.rows, 'Changed')} changed, ${count(plan.rows, 'Same')} the same, ${count(plan.rows, 'Refused')} refused`}>Nothing is saved yet. Refused rows are left out.<//>
      ${count(plan.rows, 'Changed') > 0 && html`<${Choice} label="Items already in the list" value=${change} onValue=${setChange} options=${[{ value: 'yes', label: 'Change them' }, { value: 'no', label: 'Leave them as they are' }]} />`}
      <${DataTable} caption="Rows of the file" rows=${plan.rows} columns=${[{ key: 'line', title: 'Row', type: 'number' }, { key: 'Code', title: 'Code' }, { key: 'Name', title: 'Item' }, { key: 'does', title: 'What happens', render: (r) => html`<${StatusTag} tone=${TONES[r.does]}>${r.does}<//>` }, { key: 'why', title: 'Why', wrap: true }]} />`}
  <//><//>`;
}
