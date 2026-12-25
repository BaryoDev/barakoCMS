import { html, Button, Checkbox, Choice, Columns, DataTable, Form, Loading, Notice, QuantityInput, Row, Select, Stack, Tabs, TextInput, checkQuantity, dec, qty, useForm, useLoad, useKept, useState } from '../../../shell/kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { recordCount } from '../commands.mjs';
import { isBlank, listAll } from '../commands/common.mjs';
import { COUNT_STATE, CountTag, ItemPicker, NoPlaces, Page, PlaceSelect, asOptions, inUse, linesText, nameIn, plural, runNumbered, useNarrow, TheOne, numberColumn } from './common.mjs';
import { CountFile } from './count-file.mjs';
import { OneCount } from './count-one.mjs';
import { readStock } from './data.mjs';
import { FirstGoods } from './first-goods.mjs';
import { LineList, Narrow, Wide, focusLine, toNextBox } from './lines.mjs';
import { CountSheet } from './stock-print.mjs';

async function readCounts(store) {
  const [counts, places, staff] = await Promise.all(['stockCount', 'location', 'staff'].map((type) => listAll(store, type)));
  const rows = counts.map((c) => ({ ...c, place: nameIn(places, c.Location), person: nameIn(staff, c.CountedBy), items: c.Lines.length, differences: c.Lines.filter((line) => line.Expected !== line.Counted).length }));
  return { rows, open: rows.filter((c) => c.state === 'Open').length };
}

export const Count = (props) => (props.params.id ? html`<${OneCount} key=${props.params.id} ...${props} />` : html`<${CountStart} ...${props} />`);

function CountStart(props) {
  const { store, navigate } = props;
  const [tab, setTab] = useKept('tab', 'now');
  const read = useLoad(() => readCounts(store), [store]);
  const waiting = read.value?.open ?? 0;
  return html`<${Page} title="Count stock" sub="Count what is on the shelf and type it. Only what you typed is saved, so you can count a part at a time.">
    ${waiting > 0 && tab === 'now' && html`<${Notice} tone="wait" title=${`${plural(waiting, 'count')} ${waiting === 1 ? 'waits' : 'wait'} for posting`} action=${html`<${Button} onClick=${() => setTab('past')}>See the counts<//>`}>Stock changes only when the differences are posted.<//>`}
    <${Tabs} label="Counts" value=${tab} onValue=${setTab} tabs=${[{ id: 'now', title: 'Count now' }, { id: 'past', title: 'Counts made', count: read.value?.rows.length }]}>
      ${tab === 'now' ? html`<${CountNow} ...${props} />` : html`<${Loading} of=${read}>${() => html`<${DataTable} caption="Counts made" rows=${read.value.rows} sort="-Number" onOpen=${(r) => navigate('inventory-count', { id: r.id })} empty=${{ title: 'No counts yet', body: 'A count you save is listed here.' }}
        columns=${[numberColumn('Count'), { key: 'state', title: 'Status', value: (r) => COUNT_STATE[r.state]?.[1], render: (r) => html`<${CountTag} state=${r.state} />` }, { key: 'BusinessDate', title: 'Day', type: 'date' }, { key: 'place', title: 'Place' }, { key: 'items', title: 'Items counted', type: 'number' }, { key: 'differences', title: 'Differences', type: 'number' }, { key: 'person', title: 'Counted by' }]} />`}<//>`}
    <//>
  <//>`;
}

function CountNow(props) {
  const { store, navigate } = props;
  const read = useLoad(() => readStock(store, {}), [store]);
  return html`<${Loading} of=${read}>${() => (read.value.lists.places.length === 0 ? html`<${NoPlaces} navigate=${navigate} />` : html`<${CountForm} ...${props} stock=${read.value} />`)}<//>`;
}

const STEP = 60;

function CountForm({ store, ctx, run, navigate, stock }) {
  const { lists, categories } = stock;
  const narrow = useNarrow();
  const [limit, setLimit] = useState(STEP);
  const [open, setOpen] = useState('');
  const me = useLoad(() => staffOf(store, ctx), [store, ctx.user.id]);
  const typed = (v) => stock.rows.filter((r) => !isBlank(v[`is-${r.id}`]));
  const form = useForm({
    draft: 'stock-count', initial: { place: lists.home, category: '', show: 'all', by: '', note: '', peek: false },
    check: (v) => ({ lines: typed(v).length === 0 && 'Type what you counted of at least one item. An empty shelf is 0.' }),
    submit: async (v) => {
      const lines = typed(v).map((r) => ({ item: r.id, counted: v[`is-${r.id}`] }));
      const done = await runNumbered({ run, store }, recordCount, { location: v.place, countedBy: v.by || me.value?.id, note: v.note.trim() || undefined, lines }, (number, r) => ({
        title: `${TheOne('Count', number)} of ${linesText(lines.length)} is saved`, detail: r.result.differences === 0 ? 'Everything agrees with the list.' : `${plural(r.result.differences, 'difference')} to look at. Stock has not changed yet.`,
      }));
      navigate('inventory-count', { id: done.result.id });
    },
  });
  const v = form.values;
  const here = (r) => r.by[v.place] ?? 0;
  const wanted = stock.rows.filter((r) => (!v.category || r.categoryId === v.category) && (v.show === 'all' || (v.show === 'low' ? r.isLow : v.show === 'here' ? here(r) !== 0 || !isBlank(v[`is-${r.id}`]) : !isBlank(v[`is-${r.id}`]))));
  const rows = wanted.slice(0, limit);
  const count = typed(v).length;
  const go = (item) => { form.set({ category: '', show: 'all' }); setLimit(Math.max(limit, stock.rows.findIndex((r) => r.id === item.id) + STEP)); focusLine(item.id); };
  const off = (r) => { const text = v[`is-${r.id}`]; if (isBlank(text) || checkQuantity(text, { places: 4 })) return null; return dec(text).sub(here(r)).toNumber(); };
  const columns = [
    v.peek && { key: 'here', title: 'The list says', phone: 'half', render: (r) => `${qty(here(r))} ${r.unit}` },
    { key: 'is', title: 'Counted', box: true, width: 200, phone: v.peek ? 'half' : 'full', render: (r) => html`<${QuantityInput} label=${`Counted: ${r.name}`} hideLabel places=${4} unit=${r.unit} onEnter=${toNextBox} ...${form.field(`is-${r.id}`)} />` },
    v.peek && { key: 'off', title: 'Difference', phone: 'half', last: true, render: (r) => { const by = off(r); return by === null ? '' : by === 0 ? 'None' : html`<strong>${by > 0 ? '+' : ''}${qty(by)}</strong>`; } },
  ];
  const comeIn = typed(v).filter((r) => off(r) > 0).map((r) => ({ item: r.id, name: r.name }));
  const fill = (found) => form.set(Object.fromEntries(found.map((f) => [`is-${f.item}`, f.counted])));
  const choices = html`<${Stack}>
    <${Narrow}><${Select} label="Only this category" options=${[{ value: '', label: 'All categories' }, ...asOptions(categories)]} ...${form.field('category')} /><//>
    <${Choice} label="Show" hideLabel options=${[{ value: 'all', label: 'All' }, { value: 'here', label: 'In stock here' }, { value: 'low', label: 'Low or none' }, { value: 'typed', label: `Counted (${count})` }]} ...${form.field('show')} />
    <${Row}><${Button} icon="print" onClick=${() => setOpen('print')}>Sheet to count with<//><${Button} onClick=${() => setOpen('file')}>Load a file<//><//>
    <${Checkbox} label="Show what the list says" hint="Better left off while you count, so that you count and do not copy." ...${form.field('peek')} />
  <//>`;
  return html`<${Wide}><${Form} form=${form} hotkey="F9" submitLabel=${count === 0 ? 'Save the count' : `Save the count of ${linesText(count)}`}><${Stack}>
    <${Narrow}><${PlaceSelect} label="Where" places=${lists.places} ...${form.field('place')} /><//>
    ${narrow ? html`<details><summary>Choose items, print a sheet or load a file</summary>${choices}</details>` : choices}
    <${Narrow}><${ItemPicker} label="Go to an item" items=${stock.rows.map((r) => r.item)} units=${lists.units} onPick=${go} /><//>
    ${narrow && count > 0 && html`<${Row}><${Button} icon="check" busy=${form.busy} onClick=${() => form.submit()}>Save now, ${count} counted<//><//>`}
    <${LineList} title="Items to count" rows=${rows} columns=${columns} name=${(r) => r.name} sub=${(r) => [r.code, r.category].filter(Boolean).join(', ')} empty=${{ title: 'No items to show', body: 'Choose All, or another category.' }} />
    ${wanted.length > limit && html`<${Button} onClick=${() => setLimit(limit + STEP)}>Show more, ${wanted.length - limit} left<//>`}
    ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
    <${Narrow}><${Columns} min=${220}><${Select} label="Counted by" options=${asOptions(inUse(lists.staff))} ...${form.field('by')} value=${v.by || (me.value?.id ?? '')} /><${TextInput} label="Note" ...${form.field('note')} /><//><//>
    ${comeIn.length > 0 && html`<${Narrow}><${FirstGoods} ...${{ store, ctx }} place=${v.place} rows=${comeIn} then="post the count" /><//>`}
    <p class="hint">Save as soon as a shelf is counted. What is sold after that is not taken for a difference.</p>
  <//><//>
  ${open === 'print' && html`<${CountSheet} ...${{ store, ctx, rows: wanted, placeName: nameIn(lists.places, v.place) }} onClose=${() => setOpen('')} />`}
  ${open === 'file' && html`<${CountFile} items=${stock.rows.map((r) => r.item)} units=${lists.units} onLoad=${fill} onClose=${() => setOpen('')} />`}<//>`;
}
