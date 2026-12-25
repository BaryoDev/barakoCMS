import { html, Button, Choice, Form, Loading, Notice, QuantityInput, Stack, TextInput, checkQuantity, dec, money, qty, sum, useForm, useLoad } from '../../../shell/kit.mjs';
import { isBlank } from '../commands/common.mjs';
import { ItemPicker, NoPlaces, Page, PlaceSelect, REASONS, above, inUse, linesText, nameIn, readLists, reasonText } from './common.mjs';
import { readHere } from './data.mjs';
import { FirstGoods } from './first-goods.mjs';
import { LineList, Narrow, Wide, focusLine, toNextBox } from './lines.mjs';
import { adjustWithNote } from './together.mjs';

export function Adjust(props) {
  const { store, navigate } = props;
  const read = useLoad(() => readLists(store), [store]);
  return html`<${Page} title="Correct the stock" sub="For goods that broke, expired, were lost, found or used, and for a wrong number" more=${html`<${Button} onClick=${() => navigate('inventory-adjustments')}>Past corrections<//>`}>
    <${Loading} of=${read}>${() => (read.value.places.length === 0 ? html`<${NoPlaces} navigate=${navigate} />` : html`<${AdjustForm} ...${props} lists=${read.value} />`)}<//>
  <//>`;
}

const WAY = { out: { title: 'How many are gone', sign: -1 }, in: { title: 'How many were found', sign: 1 }, set: { title: 'How many are there now' } };
const typed = (text) => (isBlank(text) || checkQuantity(text, { places: 4 }) ? null : dec(text));

function AdjustForm({ store, ctx, run, lists, params }) {
  const wayOf = (v) => WAY[REASONS.find((r) => r.value === v.reason)?.way ?? 'set'];
  const form = useForm({
    draft: params.item ? `stock-adjust-${params.item}` : 'stock-adjust', initial: { place: params.location || lists.home, reason: '', note: '', lines: params.item ? [params.item] : [] },
    check: (v) => ({
      reason: !v.reason && 'Choose the reason.', note: v.reason === 'Other' && !v.note.trim() && 'Write what happened.', lines: v.lines.length === 0 && 'Add at least one item.',
      ...Object.fromEntries(v.lines.map((id) => [`qty-${id}`, (wayOf(v).sign ? !above(typed(v[`qty-${id}`]) ?? 0) : typed(v[`qty-${id}`]) === null) && 'Type how many.'])),
    }),
    submit: async (v) => {
      const { sign } = wayOf(v);
      const lines = v.lines.map((id) => ({ item: id, ...(sign ? { qty: dec(v[`qty-${id}`]).mul(sign).toString() } : { newQty: v[`qty-${id}`] }) }));
      const change = new Map(v.lines.map((id) => [id, changeOf(v, id)]));
      const undo = { location: v.place, reason: 'Correction', note: `Takes back: ${reasonText(v.reason).toLowerCase()}`, lines: lines.map(({ item }) => ({ item, qty: change.get(item).neg().toString() })).filter((line) => !dec(line.qty).isZero()) };
      await run(adjustWithNote, { location: v.place, reason: v.reason, note: v.note.trim() || undefined, lines }, { saved: (r) => ({
        title: `Stock of ${linesText(r.result.changed)} corrected in ${nameIn(lists.places, v.place)}`, detail: ['It is listed under Past counts and corrections.', ...r.result.warnings].join(' '),
        undoLabel: 'Take it back', undo: () => run(adjustWithNote, undo, { saved: 'The correction is taken back. Both stay in the list.' }),
      }) });
    },
  });
  const v = form.values;
  const { value: here } = useLoad(() => readHere(store, v.place), [store, v.place]);
  const at = (id) => dec(here?.get(id)?.qty ?? 0);
  const way = wayOf(v);
  function changeOf(values, id) {
    const number = typed(values[`qty-${id}`]);
    if (number === null) return dec(0);
    const { sign } = wayOf(values);
    return sign ? number.mul(sign) : number.sub(at(id));
  }
  const items = v.lines.map((id) => lists.items.find((item) => item.id === id)).filter(Boolean);
  const valueOf = (item) => changeOf(v, item.id).mul(here?.get(item.id)?.average ?? item.Cost ?? 0).round(2);
  const add = (item) => { if (!v.lines.includes(item.id)) form.set({ lines: [...v.lines, item.id], [`qty-${item.id}`]: '' }); focusLine(item.id); };
  const change = (item) => { const by = changeOf(v, item.id); return by.isZero() ? '0' : `${by.cmp(0) > 0 ? '+' : ''}${qty(by)}`; };
  const comeIn = items.filter((item) => changeOf(v, item.id).cmp(0) > 0).map((item) => ({ item: item.id, name: item.Name }));
  const columns = [
    { key: 'here', title: 'The list says', render: (item) => qty(at(item.id)) },
    { key: 'qty', title: way.title, box: true, width: 190, phone: 'full', render: (item) => html`<${QuantityInput} label=${`${way.title}: ${item.Name}`} hideLabel places=${4} unit=${item.Unit} onEnter=${toNextBox} ...${form.field(`qty-${item.id}`)} />` },
    { key: 'change', title: 'Change', render: change }, { key: 'after', title: 'Then', render: (item) => html`<strong>${qty(at(item.id).add(changeOf(v, item.id)))}</strong>` },
  ];
  return html`<${Wide}><${Form} form=${form} hotkey="F9" submitLabel="Correct the stock"><${Stack}>
    <${Choice} label="What happened?" required options=${REASONS} ...${form.field('reason')} />
    <${Narrow}><${Stack}><${PlaceSelect} label="Where" places=${lists.places} ...${form.field('place')} /><${TextInput} label=${v.reason === 'Other' ? 'What happened' : 'Note'} required=${v.reason === 'Other'} ...${form.field('note')} /><//><//>
    <${LineList} title="Items to correct" rows=${items} columns=${columns} name=${(item) => item.Name} sub=${(item) => item.Code} onRemove=${(item) => form.set({ lines: v.lines.filter((id) => id !== item.id) })} empty=${{ title: 'No items yet', body: 'Find the first one below.' }} />
    ${form.errors.lines && html`<${Notice} tone="bad" live title=${form.errors.lines} />`}
    <${Narrow}><${ItemPicker} items=${inUse(lists.items).filter((i) => i.TrackStock)} units=${lists.units} has=${(item) => `${qty(at(item.id))} ${item.Unit}`} onPick=${add} /><//>
    ${comeIn.length > 0 && html`<${Narrow}><${FirstGoods} ...${{ store, ctx }} place=${v.place} rows=${comeIn} then="correct the stock" /><//>`}
    ${items.length > 0 && html`<p>Value of the change, at average cost: <strong>${money(sum(items.map(valueOf)), { currency: true })}</strong></p>`}
  <//><//><//>`;
}
