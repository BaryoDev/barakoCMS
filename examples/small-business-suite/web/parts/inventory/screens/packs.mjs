import { html, Button, Columns, Dialog, Form, Loading, Notice, Panel, QuantityInput, Stack, TextInput, dec, qty, useForm, useLoad, useState, useToast } from '../../../shell/kit.mjs';
import { staffOf } from '../../hotel/commands/rooms.mjs';
import { addPack, makePack, openPack } from '../commands.mjs';
import { packHistory, packs as readPacks } from '../reports.mjs';
import { ItemPicker, NoPlaces, Page, PlaceSelect, above, inUse, plural, readLists, runNumbered, numberColumn } from './common.mjs';
import { ShortTable } from './list.mjs';

const isWhole = (text) => /^\d+$/.test(String(text ?? '').replaceAll(',', '').trim());

/** A pack and what is inside it are two items. Here a pack becomes loose pieces, or loose pieces a pack again. */
export function Packs(props) {
  const { store, ctx, run, navigate } = props;
  const [location, setLocation] = useState('');
  const [dialog, setDialog] = useState(null);
  const read = useLoad(async () => {
    const lists = await readLists(store);
    const [now, past] = await Promise.all([readPacks(store, { location: location || lists.home }), packHistory(store)]);
    return { lists, now, past };
  }, [store, location]);
  const { lists, now, past } = read.value ?? {};
  const place = location || lists?.home;
  const mayAdd = store.can('create', 'itemPack');
  const change = (pack, way) => (event) => { event.stopPropagation(); setDialog({ pack, way }); };
  const add = mayAdd && lists?.places.length > 0 && html`<${Button} icon="plus" onClick=${() => setDialog({ add: true })}>Add a pack<//>`;
  return html`<${Page} title="Open a pack" sub="Turn a case into pieces to sell one by one, or put pieces back in a case" more=${add}>
    <${Loading} of=${read}>${() => (lists.places.length === 0 ? html`<${NoPlaces} navigate=${navigate} />` : html`<${Stack}>
      ${lists.places.length > 1 && html`<${Columns} min=${260}><${PlaceSelect} places=${lists.places} value=${place} onValue=${setLocation} /><//>`}
      <${ShortTable} caption="Packs" rows=${now.rows} sort="name" empty=${{ title: 'No packs yet', body: mayAdd ? 'Add a pack to say which item is inside another, and how many.' : 'The owner or a supervisor says here which item is inside another, and how many.' }}
        columns=${[{ key: 'name', title: 'Pack', wrap: true }, { key: 'qty', title: 'On hand', type: 'qty', render: (r) => `${qty(r.qty)} ${r.unit}` }, { key: 'holds', title: 'One contains', value: (r) => `${qty(r.factor)} ${r.insideUnit} of ${r.insideName}`, wrap: true }, { key: 'insideQty', title: 'Loose now', type: 'qty', render: (r) => `${qty(r.insideQty)} ${r.insideUnit}` },
          { key: 'do', title: 'Change', sort: false, value: () => '', render: (r) => html`<div class="row"><${Button} disabled=${dec(r.qty).cmp(1) < 0} onClick=${change(r, 'Open')}>Open<span class="unseen"> ${r.name}</span><//><${Button} quiet disabled=${dec(r.insideQty).cmp(r.factor) < 0} onClick=${change(r, 'Make')}>Pack again<span class="unseen"> ${r.name}</span><//></div>` }]} />
      <${Panel} title="Opened and packed before"><${ShortTable} caption="Opened and packed before" rows=${past.rows} capped=${past.capped && 'For older ones open the stock card of the item.'} sort="-number" empty=${{ title: 'Nothing was opened yet', body: 'Every pack that is opened or made is listed here with its number.' }}
        columns=${[numberColumn('Number', 'number'), { key: 'date', title: 'Day', type: 'date' }, { key: 'way', title: 'What', value: (r) => `${r.way === 'Open' ? 'Opened' : 'Packed again'} ${qty(r.packs)}` }, { key: 'name', title: 'Pack', wrap: true }, { key: 'pieces', title: 'Pieces', type: 'qty', render: (r) => `${qty(r.pieces)} ${r.insideUnit}` }, { key: 'value', title: 'Value', type: 'money', desk: true }, { key: 'by', title: 'By', value: (r) => [r.staff, r.place].filter(Boolean).join(', '), wrap: true, desk: true }, { key: 'note', title: 'Note', wrap: true, desk: true }]} /><//>
    <//>`)}<//>
    ${dialog?.add && html`<${AddPack} ...${{ store, run, lists }} onClose=${() => setDialog(null)} />`}
    ${dialog?.pack && html`<${ChangePack} ...${{ store, ctx, run, place }} ...${dialog} onClose=${() => setDialog(null)} />`}
  <//>`;
}

function ChangePack({ store, ctx, run, place, pack, way, onClose }) {
  const isOpening = way === 'Open';
  const most = isOpening ? dec(pack.qty) : dec(pack.insideQty).div(pack.factor);
  const form = useForm({
    initial: { packs: '1', note: '' },
    check: (v) => ({ packs: !isWhole(v.packs) || !above(v.packs) ? 'Type how many whole packs.' : dec(v.packs).cmp(most) > 0 && (isOpening ? `Only ${qty(pack.qty)} on hand.` : `${qty(pack.insideQty)} ${pack.insideUnit} loose is not enough for that.`) }),
    submit: async (v) => {
      const input = { pack: pack.id, location: place, packs: v.packs, staff: (await staffOf(store, ctx))?.id };
      const words = (opened) => (number, r) => ({ title: `${plural(Number(v.packs), 'pack')} ${opened ? 'opened' : 'packed again'}${number && `, ${number}`}`, detail: `${qty(r.result.pieces)} ${pack.insideUnit} of ${pack.insideName} ${opened ? 'can be sold one by one' : 'went into it'}.` });
      const [command, back] = isOpening ? [openPack, makePack] : [makePack, openPack];
      await runNumbered({ run, store }, command, { ...input, note: v.note.trim() || undefined }, (number, r) => ({
        ...words(isOpening)(number, r), undoLabel: isOpening ? 'Pack it again' : 'Open it again', undo: () => runNumbered({ run, store }, back, { ...input, note: `Takes back ${number || 'what was done without internet'}` }, words(!isOpening)),
      }));
      onClose();
    },
  });
  const pieces = isWhole(form.values.packs) ? dec(form.values.packs.replaceAll(',', '')).mul(pack.factor) : null;
  return html`<${Dialog} open title=${isOpening ? `Open ${pack.name}` : `Pack ${pack.insideName} again`} onClose=${onClose}><${Form} form=${form} hotkey="F9" submitLabel=${isOpening ? 'Open it' : 'Pack it'} onCancel=${onClose}><${Stack}>
    <${QuantityInput} label="How many packs" big required unit=${pack.unit} places=${0} ...${form.field('packs')} />
    <p>${pieces ? html`${isOpening ? 'This gives' : 'This takes'} <strong>${qty(pieces)} ${pack.insideUnit}</strong> of ${pack.insideName}.` : `One contains ${qty(pack.factor)} ${pack.insideUnit}.`}</p>
    <${TextInput} label="Note" ...${form.field('note')} />
  <//><//><//>`;
}

function AddPack({ store, run, lists, onClose }) {
  const toast = useToast();
  const items = inUse(lists.items).filter((item) => item.TrackStock);
  const form = useForm({
    initial: { item: '', holds: '', factor: '' },
    check: (v) => ({ item: !v.item && 'Find the item that is the pack.', holds: !v.holds ? 'Find the item that is inside.' : v.holds === v.item && 'A pack cannot hold itself.', factor: !above(v.factor) && 'Type how many are inside.' }),
    submit: async (v) => {
      await run(addPack, v);
      toast.good({ title: `${named(v.item)} can now be opened`, detail: `It contains ${qty(v.factor)} of ${named(v.holds)}.` });
      onClose();
    },
  });
  const v = form.values;
  const named = (id) => items.find((item) => item.id === id)?.Name ?? '';
  const choose = (field, label) => html`<${Stack} tight><${ItemPicker} label=${label} items=${items} units=${lists.units} onPick=${(item) => form.set({ [field]: item.id })} />
    ${v[field] && html`<p><strong>${named(v[field])}</strong></p>`}${form.errors[field] && html`<${Notice} tone="bad" live title=${form.errors[field]} />`}<//>`;
  return html`<${Dialog} open title="Add a pack" onClose=${onClose}><${Form} form=${form} submitLabel="Save the pack" onCancel=${onClose}><${Stack}>
    <p class="hint">Both must be items in the list, each with its own price. If you buy by the case but only sell by the piece, a unit on the item is enough.</p>
    ${choose('item', 'The pack')}${choose('holds', 'What is inside')}
    <${QuantityInput} label="How many are inside" required unit=${items.find((item) => item.id === v.holds)?.Unit} ...${form.field('factor')} />
  <//><//><//>`;
}
