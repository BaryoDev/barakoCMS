import { html, Screen, Button, DataTable, Dialog, Form, Stack, Row, Loading, Notice, StatusTag, TextInput, useForm, useLoad, useKept, useState, useToast, errorText, matchOptions, CsvExport } from '../../../shell/kit.mjs';
import { useFound } from '../../shared/find-customers.mjs';
import { PaperTable } from './paper-table.mjs';
import { flat } from './common.mjs';
import { ReportPrint as PrintSheet } from './report-kit.mjs';
import { sortRows } from '../../../shell/table.mjs';

const given = (data) => Object.fromEntries(Object.entries(data).filter(([, value]) => value !== undefined && value !== null && value !== ''));

/** Writes one entry of a list that is kept up to date in place. A change made by somebody else meanwhile is refused, not overwritten. */
export async function saveEntry(store, ctx, type, entry, data) {
  if (entry) return store.update(entry.id, given({ ...entry.data, ...data }), { version: entry.version });
  return store.batch([{ op: 'create', contentType: type, id: ctx.id(), data: given(data) }], { key: ctx.id() });
}

/**
 * One list in Setup: a table, a search box, and a dialog to add or change a row.
 * toForm(row or null, lists) gives the boxes, toData(values) what is stored, fields(form, lists, entry, all, isPart) the boxes on screen, where isPart says that `all` is not everything.
 * view({ row, close, change, reload }) shows an entry first, before it is changed. query narrows what is listed, search(row, lists) gives more words that find a row.
 * save({ entry, values, lists }) replaces the plain save of one entry, saved runs after it, older(text) finds entries in the store when there are more than are read (query.limit), before(...) makes room for it and gives back what undoes that. print is the id of the paper, more adds buttons above the list, after is what stands below it, useWords are the words for in use and not in use.
 */
export function SetupList({ store, ctx, type, title, intro, one, columns, lists: needed = [], toForm, toData, check, fields, sort, note, canEdit = true, embedded, save, before, saved, size, print, printColumns, more, query, older, search, view, after, useWords: [inUse, notInUse] = ['In use', 'Not in use'] }) {
  const read = useLoad(async () => {
    const [entries, ...others] = await Promise.all([[type, query], ...needed.map((t) => [t])].map(([t, only]) => store.list(t, only)));
    return { entries, lists: Object.fromEntries(needed.map((t, i) => [t, others[i].map(flat)])) };
  }, [store, type]);
  const [find, setFind] = useKept('find', '');
  const [editing, setEditing] = useState(null);
  const [printing, setPrinting] = useState(false);
  const [viewing, setViewing] = useState(null);
  const may = canEdit && store.can('create', type);
  const isPart = Boolean(older && read.value?.entries.capped);
  const looked = useFound(isPart ? older : null, find, read.value);
  const missing = isPart && (looked.found ? looked.found.capped && 'Type more of the name to find the others.' : 'Search to find any of the older ones.');
  const entries = looked.found ?? read.value?.entries ?? [];
  const all = entries.map(flat);
  const shown = columns(read.value?.lists ?? {});
  const textOf = (row) => [...shown.map((c) => (c.value ? c.value(row) : row[c.key])), search?.(row, read.value?.lists ?? {})].join(' ');
  const found = find ? matchOptions(all.map((row) => ({ id: row.id, title: textOf(row), row })), find).map((o) => o.row) : all;
  const withUse = [...shown, { key: 'Inactive', title: inUse, value: (r) => (r.Inactive ? 'No' : 'Yes'), render: (r) => (r.Inactive ? html`<${StatusTag}>${notInUse}<//>` : 'Yes') }];
  const table = entries.some((e) => e.data.Inactive) ? withUse : shown;
  const change = (row) => { setViewing(null); setEditing({ entry: entries.find((e) => e.id === row.id) }); };
  const seen = viewing && all.find((row) => row.id === viewing);
  const add = may && html`<${Button} main icon="plus" disabled=${!read.value} onClick=${() => setEditing({ entry: null })}>Add ${one}<//>`;
  const tools = html`${more?.({ all, lists: read.value?.lists, reload: read.reload })}${print && html`<${Button} icon="print" disabled=${!read.value} onClick=${() => setPrinting(true)}>Print<//>`}<${CsvExport} name=${title.toLowerCase().replace(/\W+/g, '-')} columns=${table} rows=${found} capped=${missing} />`;
  const body = html`<${Stack}>
    ${note?.(read.value)}
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${(all.length > 0 || find) && html`<div style=${{ maxWidth: '460px' }}><${TextInput} label="Search" value=${find} onValue=${setFind} placeholder="Type any part" /></div>`}
      ${looked.error && html`<${Notice} tone="bad" live title=${`This could not be read. ${errorText(looked.error).title}`}>${errorText(looked.error).detail}<//>`}
      ${looked.looking && html`<p role="status">Searching...</p>`}
      <${DataTable} caption=${title} columns=${table} rows=${found} capped=${missing} sort=${sort} onOpen=${view ? (row) => setViewing(row.id) : may ? change : undefined} openLabel=${view ? 'Open' : 'Change'}
        empty=${{ title: find ? 'Nothing matches' : 'Nothing here yet', body: find ? 'Type less, or check the spelling.' : `Add the first ${one.replace(/^an? /, '')} to start.` }} />
    <//>`}<//>
    ${after}
    ${seen && view({ row: seen, close: () => setViewing(null), change: may && (() => change(seen)), reload: read.reload })}
    ${editing && html`<${Editor} key=${editing.entry?.id ?? 'new'} ...${{ store, ctx, type, one, toForm, toData, check, fields, save, before, saved, size, lists: read.value.lists, all, isPart, entry: editing.entry, onClose: () => setEditing(null) }} />`}
    ${printing && html`<${PrintSheet} name=${print} store=${store} ctx=${ctx} title=${title} onClose=${() => setPrinting(false)}>${() => html`<${PaperTable} columns=${printColumns?.(read.value.lists) ?? table} rows=${sortRows(found, table, sort)} />`}<//>`}
  <//>`;
  if (embedded) return html`<${Stack}><${Row}>${add}${tools}<//>${body}<//>`;
  return html`<${Screen} title=${title} sub=${intro} more=${html`${add}${tools}`}>${body}<//>`;
}

function Editor({ store, ctx, type, one, toForm, toData, check, fields, lists, all, isPart, entry, save, before, saved, size, onClose }) {
  const toast = useToast();
  const form = useForm({
    initial: toForm(entry ? flat(entry) : null, lists),
    check: (v) => check?.(v, { all: all.filter((r) => r.id !== entry?.id), lists }) ?? {},
    submit: async (v) => {
      if (save) await save({ entry, values: v, lists });
      else {
        const data = toData(v, lists);
        const undo = await before?.({ store, ctx, data, others: all.filter((r) => r.id !== entry?.id) });
        try { await saveEntry(store, ctx, type, entry, data); } catch (error) { await undo?.(); throw error; }
        await saved?.({ store, ctx, entry, data, lists });
      }
      toast.good({ title: `${String(v.Name ?? v.Code ?? v.LastName ?? '').trim() || 'The entry'} is saved` });
      onClose();
    },
  });
  return html`<${Dialog} open title=${entry ? `Change ${one}` : `Add ${one}`} size=${size} onClose=${onClose}>
    <${Form} form=${form} submitLabel="Save" onCancel=${onClose}><${Stack}>${fields(form, lists, entry, all, isPart)}<//><//>
  <//>`;
}
