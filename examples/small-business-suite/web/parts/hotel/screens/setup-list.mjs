import { html, Screen, Button, DataTable, Dialog, Form, Stack, Row, Loading, StatusTag, TextInput, useForm, useLoad, useState, useToast, matchOptions, CsvExport, SheetTable } from '../../../shell/kit.mjs';
import { flat } from './common.mjs';
import { ReportPrint } from './report-kit.mjs';

const given = (data) => Object.fromEntries(Object.entries(data).filter(([, value]) => value !== undefined && value !== null && value !== ''));

/** Writes one entry of a list that is kept up to date in place. A change made by somebody else meanwhile is refused, not overwritten. */
export async function saveEntry(store, ctx, type, entry, data) {
  if (entry) return store.update(entry.id, given({ ...entry.data, ...data }), { version: entry.version });
  return store.batch([{ op: 'create', contentType: type, id: ctx.id(), data: given(data) }], { key: ctx.id() });
}

/**
 * One list in Setup: a table, a search box, and a dialog to add or change a row.
 * toForm(row or null, lists) gives the boxes, toData(values) what is stored, fields(form, lists, entry) the boxes on screen.
 * save({ entry, values, lists }) replaces the plain save of one entry. print is the id of the paper, more adds buttons above the list.
 */
export function SetupList({ store, ctx, type, title, intro, one, columns, lists: needed = [], toForm, toData, check, fields, sort, note, canEdit = true, embedded, save, size, print, more }) {
  const read = useLoad(async () => {
    const [entries, ...others] = await Promise.all([type, ...needed].map((t) => store.list(t)));
    return { entries, lists: Object.fromEntries(needed.map((t, i) => [t, others[i].map(flat)])) };
  }, [store, type]);
  const [find, setFind] = useState('');
  const [editing, setEditing] = useState(null);
  const [printing, setPrinting] = useState(false);
  const may = canEdit && store.can('create', type);
  const all = (read.value?.entries ?? []).map(flat);
  const shown = columns(read.value?.lists ?? {});
  const textOf = (row) => shown.map((c) => (c.value ? c.value(row) : row[c.key])).join(' ');
  const found = find ? matchOptions(all.map((row) => ({ id: row.id, title: textOf(row), row })), find).map((o) => o.row) : all;
  const withUse = [...shown, { key: 'Inactive', title: 'In use', value: (r) => (r.Inactive ? 'No' : 'Yes'), render: (r) => (r.Inactive ? html`<${StatusTag}>Not in use<//>` : 'Yes') }];
  const table = read.value?.entries.some((e) => e.data.Inactive) ? withUse : shown;
  const add = may && html`<${Button} main icon="plus" onClick=${() => setEditing({ entry: null })}>Add ${one}<//>`;
  const tools = html`${more?.({ all, lists: read.value?.lists, reload: read.reload })}${print && html`<${Button} icon="print" disabled=${!read.value} onClick=${() => setPrinting(true)}>Print<//>`}<${CsvExport} name=${title.toLowerCase().replace(/\W+/g, '-')} columns=${table} rows=${found} />`;
  const body = html`<${Stack}>
    ${note?.(read.value)}
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${all.length > 0 && html`<${TextInput} label="Search" value=${find} onValue=${setFind} placeholder="Type any part" />`}
      <${DataTable} caption=${title} columns=${table} rows=${found} capped=${read.value.entries.capped} sort=${sort} onOpen=${may ? (row) => setEditing({ entry: read.value.entries.find((e) => e.id === row.id) }) : undefined} openLabel="Change"
        empty=${{ title: find ? 'Nothing matches' : 'Nothing here yet', body: find ? 'Type less, or check the spelling.' : `Add the first ${one} to start.` }} />
    <//>`}<//>
    ${editing && html`<${Editor} key=${editing.entry?.id ?? 'new'} ...${{ store, ctx, type, one, toForm, toData, check, fields, save, size, lists: read.value.lists, all, entry: editing.entry, onClose: () => setEditing(null) }} />`}
    ${printing && html`<${ReportPrint} name=${print} store=${store} ctx=${ctx} title=${title} onClose=${() => setPrinting(false)}>${() => html`<${SheetTable} columns=${table} rows=${found} />`}<//>`}
  <//>`;
  if (embedded) return html`<${Stack}><${Row}>${add}${tools}<//>${body}<//>`;
  return html`<${Screen} title=${title} sub=${intro} more=${html`${add}${tools}`}>${body}<//>`;
}

function Editor({ store, ctx, type, one, toForm, toData, check, fields, lists, all, entry, save, size, onClose }) {
  const toast = useToast();
  const form = useForm({
    initial: toForm(entry ? flat(entry) : null, lists),
    check: (v) => check?.(v, { all: all.filter((r) => r.id !== entry?.id), lists }) ?? {},
    submit: async (v) => {
      if (save) await save({ entry, values: v, lists });
      else await saveEntry(store, ctx, type, entry, toData(v, lists));
      toast.good({ title: `${String(v.Name ?? v.Code ?? '').trim() || 'The entry'} is saved` });
      onClose();
    },
  });
  return html`<${Dialog} open title=${entry ? `Change ${one}` : `Add ${one}`} size=${size} onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save" onCancel=${onClose}><${Stack}>${fields(form, lists, entry)}<//><//>
  <//>`;
}
