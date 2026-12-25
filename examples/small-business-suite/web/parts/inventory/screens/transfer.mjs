import { html, Button, Columns, DataTable, Dialog, Form, Loading, Notice, Panel, QuantityInput, SheetRows, SheetTable, Stack, TextInput, dec, qty, showDate, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { transferStock } from '../commands.mjs';
import { ItemPicker, NoPlaces, Page, PlaceSelect, above, inUse, linesText, nameIn, readLists, runNumbered, NO_NUMBER, named, numberColumn } from './common.mjs';
import { readHere, readTransfers } from './data.mjs';
import { LineList, Narrow, Wide, focusLine, toNextBox } from './lines.mjs';
import { ShortTable } from './list.mjs';
import { Signatures } from './order.mjs';

export function Transfer(props) {
  const { store, navigate } = props;
  const read = useLoad(async () => ({ lists: await readLists(store), past: await readTransfers(store) }), [store]);
  const [open, setOpen] = useState(null);
  const places = read.value?.lists.places ?? [];
  return html`<${Page} title="Move stock" sub="From one place to another, such as the stock room to the shop">
    <${Loading} of=${read}>${() => (places.length < 2 ? (places.length === 0 ? html`<${NoPlaces} navigate=${navigate} />` : html`<${Notice} tone="info" title="There is only one place">Stock can be moved when there are two. The owner adds places in Setup.<//>`) : html`<${Stack}>
      <${MoveForm} ...${props} lists=${read.value.lists} />
      <${Panel} title="Moved before"><${ShortTable} caption="Moved before" rows=${read.value.past.rows} capped=${read.value.past.capped && 'For older ones open the stock card of the item.'} sort="-Number" onOpen=${setOpen} empty=${{ title: 'Nothing was moved yet', body: 'Every move is listed here with its number.' }}
        columns=${[numberColumn('Move'), { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'from', title: 'From' }, { key: 'to', title: 'To' }, { key: 'count', title: 'Items', type: 'number' }, { key: 'value', title: 'Value', type: 'money', desk: true }, { key: 'person', title: 'By', desk: true }]} /><//>
    <//>`)}<//>
    ${open && html`<${OneMove} ...${props} move=${open} onClose=${() => setOpen(null)} />`}
  <//>`;
}

function MoveForm({ store, ctx, run, lists, params }) {
  const other = lists.places.find((p) => p.id !== lists.home)?.id ?? '';
  const form = useForm({
    draft: 'stock-transfer', initial: { from: other, to: lists.home, lines: params.item ? [params.item] : [], note: '' },
    check: (v) => ({ to: v.from === v.to && 'Choose two different places.', lines: v.lines.length === 0 && 'Add at least one item.', ...Object.fromEntries(v.lines.map((id) => [`qty-${id}`, !above(v[`qty-${id}`]) && 'Type how many.'])) }),
    submit: async (v) => {
      const lines = v.lines.map((id) => ({ item: id, qty: v[`qty-${id}`] }));
      const staff = (await staffOf(store, ctx))?.id;
      const back = { from: v.to, to: v.from, lines, staff };
      return runNumbered({ run, store }, transferStock, { from: v.from, to: v.to, lines, staff, note: v.note.trim() || undefined }, (number) => ({
        title: `${linesText(lines.length)} moved to ${nameIn(lists.places, v.to)}${number && `, ${number}`}`, detail: `${nameIn(lists.places, v.from)} has less by the same amount. If this was wrong, move it back.`,
        undoLabel: 'Move it back', undo: () => runNumbered({ run, store }, transferStock, { ...back, note: `Takes back ${number || 'a move made without internet'}` }, (again) => ({ title: `Moved back to ${nameIn(lists.places, v.from)}${again && `, ${again}`}` })),
      }));
    },
  });
  const v = form.values;
  const { value: here } = useLoad(() => readHere(store, v.from), [store, v.from]);
  const { value: there } = useLoad(() => readHere(store, v.to), [store, v.to]);
  const items = v.lines.map((id) => lists.items.find((item) => item.id === id)).filter(Boolean);
  const at = (map, item) => map?.get(item.id)?.qty ?? 0;
  const add = (item) => { if (!v.lines.includes(item.id)) form.set({ lines: [...v.lines, item.id], [`qty-${item.id}`]: '' }); focusLine(item.id); };
  const wanted = (item) => (above(numberOr0(v[`qty-${item.id}`])) ? numberOr0(v[`qty-${item.id}`]) : 0);
  const short = items.filter((item) => dec(wanted(item)).cmp(at(here, item)) > 0);
  const columns = [
    { key: 'from', title: `Now in ${nameIn(lists.places, v.from)}`, phone: 'half', render: (item) => qty(at(here, item)) }, { key: 'to', title: `Now in ${nameIn(lists.places, v.to)}`, phone: 'half', render: (item) => qty(at(there, item)) },
    { key: 'qty', title: 'Move', box: true, width: 170, phone: 'half', render: (item) => html`<${QuantityInput} label=${`Move ${item.Name}`} hideLabel unit=${item.Unit} onEnter=${toNextBox} ...${form.field(`qty-${item.id}`)} />` },
    { key: 'after', title: `Then in ${nameIn(lists.places, v.to)}`, phone: 'half', last: true, render: (item) => html`<strong>${qty(dec(at(there, item)).add(wanted(item)))}</strong>` },
  ];
  return html`<${Wide}><${Form} form=${form} hotkey="F9" submitLabel=${`Move to ${nameIn(lists.places, v.to)}`}><${Stack}>
    <${Narrow}><${Columns} min=${200}><${PlaceSelect} label="From" places=${lists.places} ...${form.field('from')} /><${PlaceSelect} label="To" places=${lists.places} ...${form.field('to')} /><//><//>
    <${LineList} title="Items to move" rows=${items} columns=${columns} name=${(item) => item.Name} sub=${(item) => item.Code} onRemove=${(item) => form.set({ lines: v.lines.filter((id) => id !== item.id) })} empty=${{ title: 'No items yet', body: 'Find the first one below.' }} />
    ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
    ${short.length > 0 && html`<${Notice} tone="wait" title=${`More than ${nameIn(lists.places, v.from)} has`}>${short.map((item) => item.Name).join(', ')}. Check the number, or count that place first.<//>`}
    <${Narrow}><${Stack}><${ItemPicker} items=${inUse(lists.items).filter((i) => i.TrackStock)} units=${lists.units} has=${(item) => `${qty(at(here, item))} ${item.Unit}`} onPick=${add} /><${TextInput} label="Note" ...${form.field('note')} /><//><//>
  <//><//><//>`;
}
const numberOr0 = (text) => { try { return dec(text || 0); } catch { return dec(0); } };

function OneMove({ store, ctx, move, onClose }) {
  const [printing, setPrinting] = useState(false);
  const columns = [{ key: 'name', title: 'Item' }, { key: 'unit', title: 'Unit' }, { key: 'qty', title: 'Moved', type: 'qty' }];
  if (printing) return html`<${ReportPrint} name="stock-transfer" store=${store} ctx=${ctx} title="Stock moved" number=${move.Number || NO_NUMBER} onClose=${onClose}>${() => html`<${Stack}><${SheetRows} rows=${[['Day', showDate(move.BusinessDate)], ['From', move.from], ['To', move.to], move.Note && ['Note', move.Note]]} /><${SheetTable} columns=${columns} rows=${move.lines} /><${Signatures} who=${[['Sent by', move.person], ['Received by', '']]} /><//>`}<//>`;
  return html`<${Dialog} open title=${named('Move', move.Number)} onClose=${onClose} footer=${html`<${Button} icon="print" onClick=${() => setPrinting(true)}>Print<//>`}>
    <p>${showDate(move.BusinessDate)}, from ${move.from} to ${move.to}${move.person && `, by ${move.person}`}. ${move.Note}</p><${DataTable} caption="Items moved" columns=${columns} rows=${move.lines} />
  <//>`;
}
