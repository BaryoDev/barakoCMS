import { html, Button, Choice, DataTable, Facts, Form, KeyFigure, KeyFigures, Loading, Notice, SheetRows, SheetTable, Stack, TextInput, qty, showDate, useAction, useConfirm, useForm, useLoad, useKept, useState } from '../../../shell/kit.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { cancelCount } from '../commands.mjs';
import { countReport } from '../reports.mjs';
import { CountTag, Page, nameIn, plural, readLists, NO_NUMBER, named, theOne, TheOne } from './common.mjs';
import { readPosting } from './data.mjs';
import { FirstGoods } from './first-goods.mjs';
import { Signatures } from './order.mjs';
import { postCountWithNote } from './together.mjs';

const signed = (n) => (n === 0 ? 'None' : `${n > 0 ? '+' : ''}${qty(n)}`);
const columns = [
  { key: 'name', title: 'Item', wrap: true }, { key: 'expected', title: 'The list said', type: 'qty' }, { key: 'counted', title: 'Counted', type: 'qty' }, { key: 'difference', title: 'Difference', type: 'qty', render: (r) => html`<strong>${signed(r.difference)}</strong>` }, { key: 'unit', title: 'Unit' }, { key: 'value', title: 'Value', type: 'money', total: true }, { key: 'code', title: 'Code', nowrap: true },
];

async function readCount(store, id) {
  if ((await store.get(id))?.type?.toLowerCase() !== 'stockcount') return null;
  const [report, lists] = await Promise.all([countReport(store, { count: id }), readLists(store)]);
  return { ...report, rows: report.rows.map((r) => ({ ...r, id: r.item })), lists, posting: await readPosting(store, report.count, lists.staff) };
}

/** One saved count: what differs, why, and the button that puts it right. */
export function OneCount({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readCount(store, params.id), [store, params.id]);
  const [show, setShow] = useKept('show', '');
  const [printing, setPrinting] = useState(false);
  const { busy, go } = useAction();
  const ask = useConfirm();
  const back = html`<${Button} icon="left" onClick=${() => navigate('inventory-count')}>Count stock<//>`;
  if (!read.value) return html`<${Page} title="Count" more=${back}>${read.loading || read.error ? html`<${Loading} of=${read}>${() => null}<//>` : html`<${Notice} tone="wait" title="This count is not here">It may belong to another business.<//>`}<//>`;
  const { count, rows, differences, total, lists, posting } = read.value;
  const wrong = rows.filter((r) => r.difference !== 0);
  const view = show || (wrong.length ? 'wrong' : 'all');
  const cancel = async () => {
    const yes = await ask({ title: `Cancel ${theOne('count', count.Number)}?`, body: 'Stock stays as it is. Count again when you are ready.', confirmLabel: 'Cancel the count', danger: true, reason: 'Why?' });
    if (yes) await go(() => run(cancelCount, { count: count.id, reason: yes.reason }, { saved: { title: `${TheOne('Count', count.Number)} is cancelled`, detail: 'Stock did not change.' } }));
  };
  const facts = [['Place', nameIn(lists.places, count.Location)], ['Day', showDate(count.BusinessDate)], ['Counted by', nameIn(lists.staff, count.CountedBy) || '-'], count.state === 'Posted' && ['Posted by', posting.by || '-'], posting.note && ['Note', posting.note], count.EndReason && ['Why cancelled', count.EndReason]];
  return html`<${Page} title=${named('Count', count.Number)} sub=${html`<${CountTag} state=${count.state} />`}
    more=${html`${back}<${Button} icon="print" onClick=${() => setPrinting(true)}>Print<//>${count.state === 'Open' && store.can('transition', 'stockCount', 'Cancel') && html`<${Button} danger busy=${busy} onClick=${cancel}>Cancel the count<//>`}`}>
    <${Stack}>
      <${Facts} items=${facts} />
      <${KeyFigures} label="The count"><${KeyFigure} label="Items counted" type="number" value=${rows.length} /><${KeyFigure} label="Differences" type="number" value=${differences} tone=${differences ? 'wait' : 'good'} note=${differences ? '' : 'Everything agrees'} /><${KeyFigure} label="Value of the differences" type="money" value=${total} note="At average cost" /><//>
      ${wrong.length > 0 && wrong.length < rows.length && html`<${Choice} label="Show" hideLabel value=${view} onValue=${setShow} options=${[{ value: 'wrong', label: 'Only differences' }, { value: 'all', label: 'All that was counted' }]} />`}
      <${DataTable} key=${view} caption="Items counted" columns=${columns} rows=${view === 'wrong' ? wrong : rows} onOpen=${(r) => navigate('inventory-item', { id: r.item, location: count.Location })} openLabel="Open the stock card of" />
      ${count.state === 'Open' && html`<${FirstGoods} ...${{ store, ctx }} place=${count.Location} rows=${rows.filter((r) => r.difference > 0)} then="post the count" />`}
      ${count.state === 'Open' && html`<${PostForm} key=${count.id} ...${{ store, run, count, differences }} />`}
    <//>
    ${printing && html`<${ReportPrint} name="stock-count" store=${store} ctx=${ctx} title=${count.state === 'Open' ? 'Stock count, not posted yet' : 'Stock count'} number=${count.Number || NO_NUMBER} onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${facts} /><${SheetTable} columns=${columns.map((c) => (c.key === 'difference' ? { ...c, render: undefined } : c))} rows=${rows} totals /><${Signatures} who=${[['Counted by', nameIn(lists.staff, count.CountedBy)], count.state === 'Posted' ? ['Posted by', posting.by] : ['Approved by', '']]} /><//>`}<//>`}
  <//>`;
}

function PostForm({ store, run, count, differences }) {
  const form = useForm({
    draft: `stock-count-why-${count.id}`, initial: { why: count.Note ?? '' }, check: (v) => ({ why: differences > 0 && !v.why.trim() && 'Write what explains the differences.' }),
    submit: async (v) => {
      const input = { count: count.id, number: count.Number || NO_NUMBER.toLowerCase(), why: v.why.trim() };
      const saved = (r) => (r.result.left > 0 ? null : { title: `${TheOne('Count', count.Number)} is posted`, detail: ['Stock on hand is now what was counted.', 'If a number was wrong, count that item again.', ...(r.result.warnings ?? [])].join(' ') });
      let done;
      do done = await run(postCountWithNote, input, { saved }); while (done.result.left > 0);
    },
  });
  if (!store.can('transition', 'stockCount', 'Post')) return html`<${Notice} tone="wait" title="A supervisor or the owner posts this count">Stock changes after that. If a number looks wrong, cancel the count and count again.<//>`;
  return html`<${Form} form=${form} hotkey="F9" submitLabel=${differences === 0 ? 'Finish the count' : `Post ${plural(differences, 'difference')}`}>
    ${differences > 0 ? html`<${TextInput} label="What explains the differences?" required multiline hint="Check the largest ones again before you post. It is kept in Reports, Activity." ...${form.field('why')} />` : html`<p>Nothing needs to change.</p>`}
  <//>`;
}
