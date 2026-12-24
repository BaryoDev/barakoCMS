import { html, Button, Checkbox, Choice, Form, Loading, Panel, Stack, StatusTag, TextInput, useForm, useLoad, useToast } from '../../../shell/kit.mjs';
import { SetupList, saveEntry } from '../../hotel/screens/setup-list.mjs';
import { PlaceSelect, flat, inUse } from './common.mjs';

const KINDS = [{ value: 'Store', label: 'Shop' }, { value: 'Warehouse', label: 'Stock room' }];

export function SetupPlaces(props) {
  const { store, ctx } = props;
  return html`<${SetupList} ...${props} type="location" title="Places" one="a place" intro="Where stock is kept, and where the till sells from" lists=${['stockSetting']} sort="Name"
    note=${(value) => value && inUse(value.entries.map(flat)).length > 0 && html`<${Settings} key=${value.lists.stockSetting[0]?.id ?? 'new'} ...${{ store, ctx }} places=${inUse(value.entries.map(flat))} />`}
    columns=${({ stockSetting }) => [{ key: 'Name', title: 'Place' }, { key: 'Kind', title: 'Kind', value: (r) => KINDS.find((k) => k.value === r.Kind)?.label }, { key: 'sells', title: 'Till', value: (r) => (stockSetting?.[0]?.Location === r.id ? 'Sells from here' : ''), render: (r) => stockSetting?.[0]?.Location === r.id && html`<${StatusTag} tone="info">Sells from here<//>` }, { key: 'Address', title: 'Address', wrap: true }]}
    toForm=${(row) => ({ Name: row?.Name ?? '', Kind: row?.Kind ?? 'Store', Address: row?.Address ?? '', used: !row?.Inactive })} toData=${(v) => ({ Name: v.Name.trim(), Kind: v.Kind, Address: v.Address.trim(), Inactive: !v.used })}
    check=${(v, { all }) => ({ Name: !v.Name.trim() ? 'Write the name.' : all.some((r) => r.Name.toLowerCase() === v.Name.trim().toLowerCase()) && 'There is already a place with this name.' })}
    saved=${async ({ data }) => { if ((await store.list('stockSetting')).length === 0) await firstSettings(store, ctx, data); }}
    fields=${(form, lists, entry) => html`<${TextInput} label="Name" required ...${form.field('Name')} /><${Choice} label="Kind" options=${KINDS} ...${form.field('Kind')} /><${TextInput} label="Address" multiline hint="Printed on orders as the place to deliver to." ...${form.field('Address')} />
      ${entry && html`<${Checkbox} label="In use" hint="Move the stock out first. The old papers stay." disabled=${lists.stockSetting[0]?.Location === entry.id} ...${form.field('used')} />`}`} />`;
}

/** The first place is where the till sells from, until the owner chooses another. */
async function firstSettings(store, ctx, { Name }) {
  const place = (await store.list('location')).find((row) => row.data.Name === Name);
  await saveEntry(store, ctx, 'stockSetting', null, { BelowZero: 'Warn', Location: place?.id });
}

function Settings({ store, ctx, places }) {
  const read = useLoad(async () => ({ entry: (await store.list('stockSetting'))[0] ?? null }), [store]);
  return html`<${Loading} of=${read}>${() => html`<${SettingsForm} key=${read.value.entry?.version} ...${{ store, ctx, places }} entry=${read.value.entry} />`}<//>`;
}

function SettingsForm({ store, ctx, places, entry }) {
  const toast = useToast();
  const form = useForm({
    initial: { Location: entry?.data.Location ?? places[0].id, BelowZero: entry?.data.BelowZero ?? 'Warn' },
    submit: async (v) => { await saveEntry(store, ctx, 'stockSetting', entry, v); toast.good({ title: 'The stock settings are saved', detail: 'They count from the next sale.' }); },
  });
  return html`<${Panel} title="For the whole business"><${Form} form=${form} submitLabel="Save the settings"><${Stack}>
    <${PlaceSelect} label="The till sells from" places=${places} ...${form.field('Location')} />
    <${Choice} label="When more is taken than the list says is there" options=${[{ value: 'Warn', label: 'Allow it and warn' }, { value: 'Refuse', label: 'Refuse it' }]} ...${form.field('BelowZero')} />
  <//><//><//>`;
}
