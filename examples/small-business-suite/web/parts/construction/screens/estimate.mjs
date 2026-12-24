import { html, Screen, Button, Checkbox, Columns, DataTable, DateInput, Dialog, Empty, Form, Loading, Notice, Panel, QuantityInput, Row, Stack, checkQuantity, dec, money, qty, showDate, useAction, useConfirm, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { acceptEstimate, declineEstimate, dropEstimate, removeItem, reviseEstimate, sendEstimate } from '../commands.mjs';
import { estimateSheet } from '../reports.mjs';
import { EstimateTag, Steps, isMine, php, rateOf } from './common.mjs';
import { RatesDialog } from './estimate-form.mjs';
import { priceSteps } from './estimate-steps.mjs';
import { ItemDialog, ratesOf } from './item-dialog.mjs';
import { QuotationPaper } from './quotation.mjs';

async function readEstimate(store, id) {
  const [entry, sheet, costs] = await Promise.all([store.get(id), estimateSheet(store, { estimate: id }), store.list('unitCost', { state: 'Current' })]);
  return { entry, sheet, unitCosts: [...costs].sort((a, b) => a.data.Name.localeCompare(b.data.Name)) };
}

const itemColumns = (actions) => [
  { key: 'description', title: 'Work', wrap: true, sort: false, render: (row) => html`${row.itemNo}. ${row.description}` }, { key: 'qty', title: 'Quantity', sort: false, value: (row) => row.qty, render: (row) => html`<span class="num">${qty(row.qty)} ${row.unit}</span>` },
  { key: 'unitDirect', title: 'Cost of one', type: 'money', sort: false }, { key: 'unitPrice', title: 'Price of one', type: 'money', sort: false }, { key: 'direct', title: 'Cost', type: 'money', total: true, sort: false }, { key: 'amount', title: 'Price', type: 'money', total: true, sort: false },
  ...(actions ? [{ key: 'act', title: '', sort: false, value: () => '', render: actions }] : []),
];

function useSteps({ run, navigate, act, sheet }) {
  const ask = useConfirm();
  const step = (question, command, input, saved, then) => async () => {
    const yes = question ? await ask(question) : {};
    if (yes) await act.go(async () => { const done = await run(command, { ...input, ...(yes.reason && { reason: yes.reason }) }, { saved }); then?.(done.result); });
  };
  const of = { estimate: sheet.id };
  const toProject = () => navigate('construction-project', { id: sheet.project.id, tab: 'estimates' });
  return {
    send: step({ title: `Give ${sheet.title} to the client?`, body: `The price is ${php(sheet.totals.total)}. The work items cannot be changed after this. For another price you make a new version.`, confirmLabel: 'It goes to the client' }, sendEstimate, of, { title: `${sheet.title} is ready for the client`, detail: 'Print it, and record the answer here when it comes.' }),
    decline: step({ title: 'The client said no?', body: 'You can still make a new version.', confirmLabel: 'The client said no', reason: 'What was the reason?' }, declineEstimate, of, { title: 'Marked as declined' }),
    drop: step({ title: 'Set this draft aside?', body: 'It stays in the list as replaced and cannot be changed any more.', confirmLabel: 'Set it aside', danger: true }, dropEstimate, of, { title: 'The draft is set aside' }, toProject),
    revise: step(null, reviseEstimate, { ...of, refreshCosts: true }, { title: 'New version started', detail: 'It has the same work items at the unit costs of today. Change what is needed.' }, (result) => navigate('construction-estimate', { id: result.id })),
    remove: (row) => step({ title: `Remove ${row.description}?`, body: `${php(row.amount)} is taken off the quotation.`, confirmLabel: 'Remove it', danger: true }, removeItem, { item: row.id }, { title: `${row.description} is removed` })(),
  };
}

function AcceptDialog({ ctx, run, sheet, onClose, onSaved }) {
  const isContract = sheet.kind === 'Contract';
  const form = useForm({
    initial: { date: ctx.businessDate, retention: '10', advance: '', same: true, recovery: '', startDate: ctx.businessDate, targetDate: '' },
    check: ({ retention, advance, recovery }) => ({ retention: checkQuantity(retention, { min: 0, max: 100, places: 2 }), advance: checkQuantity(advance, { min: 0, max: 100, places: 2 }), recovery: checkQuantity(recovery, { min: 0, max: 100, places: 2 }) }),
    submit: async ({ date, retention, advance, same, recovery, startDate, targetDate }) => {
      const terms = isContract ? { retentionRate: rateOf(retention), advanceRate: rateOf(advance), recoveryRate: same ? undefined : rateOf(recovery), startDate: startDate || undefined, targetDate: targetDate || undefined } : {};
      const { result } = await run(acceptEstimate, { estimate: sheet.id, date, ...terms }, { saved: { title: isContract ? `The contract of ${php(sheet.totals.total)} is signed` : `${sheet.title} is part of the contract`, detail: isContract ? 'The project is ongoing. Costs and billings can be posted to it.' : 'Its work items are in the next billing.' } });
      onSaved(result);
    },
  });
  const percent = (name, label, hint) => html`<${QuantityInput} label=${label} hint=${hint} unit="%" places=${2} max=${100} ...${form.field(name)} />`;
  return html`<${Dialog} open title=${isContract ? 'The client accepts' : 'The client accepts the change'} onClose=${onClose}><${Form} form=${form} submitLabel=${isContract ? 'Sign the contract' : 'Add it to the contract'} onCancel=${onClose}>
    <p>${sheet.title}, <strong>${php(sheet.totals.total)}</strong></p>
    <${DateInput} label=${isContract ? 'Contract signed on' : 'Accepted on'} required ...${form.field('date')} />
    ${isContract && html`${percent('retention', 'Retention', 'The share of each billing the client keeps until the work is finished.')}
      ${percent('advance', 'Advance payment', 'The share of the contract paid before the work starts. Empty means none.')}
      ${dec(rateOf(form.values.advance)).isZero() ? null : html`<${Checkbox} label="Take back the same share from each billing" ...${form.field('same')} />${!form.values.same && percent('recovery', 'Taken back from each billing', '')}`}
      <${DateInput} label="Work starts on" ...${form.field('startDate')} /><${DateInput} label="Should be finished by" min=${form.values.startDate} ...${form.field('targetDate')} />`}
  <//><//>`;
}

function Items({ sheet, draft, onAdd, onChange, onRemove }) {
  const actions = draft && ((row) => html`<${Row}><${Button} icon="edit" aria-label=${`Change ${row.description}`} onClick=${() => onChange(row)} /><${Button} icon="trash" aria-label=${`Remove ${row.description}`} onClick=${() => onRemove(row)} /><//>`);
  if (sheet.divisions.length === 0) return html`<${Empty} title="No work items yet" body="Add each kind of work with its quantity. The price is worked out for you." action=${draft && html`<${Button} main icon="plus" onClick=${onAdd}>Add work items<//>`} />`;
  return html`<${Stack}>${sheet.divisions.map((division) => html`<${Panel} key=${division.name} title=${division.name} action=${html`<strong>${money(division.amount)}</strong>`}>
    <${DataTable} caption=${division.name} columns=${itemColumns(actions)} rows=${division.rows} phone="cards" /><//>`)}<//>`;
}

export function EstimateScreen({ store, ctx, run, navigate, params }) {
  const read = useLoad(() => readEstimate(store, params.id), [store, params.id]);
  if (!read.value) return html`<${Screen} title="Quotation"><${Loading} of=${read}>${() => null}<//><//>`;
  return html`<${EstimatePage} key=${params.id} ...${{ store, ctx, run, navigate }} data=${read.value} />`;
}

function EstimatePage({ store, ctx, run, navigate, data }) {
  const { entry, sheet, unitCosts } = data;
  const [asking, show] = useState('');
  const [item, setItem] = useState(null);
  const act = useAction();
  const steps = useSteps({ run, navigate, act, sheet });
  const isEmpty = sheet.divisions.length === 0;
  const draft = sheet.state === 'Draft' && isMine(store, 'estimateItem');
  const may = (transition) => store.can('transition', 'estimate', transition);
  const hide = () => show('');
  const change = async (row) => { setItem(await store.get(row.id)); show('item'); };
  const main = {
    Draft: !isEmpty && may('Send') && html`<${Button} main busy=${act.busy} onClick=${steps.send}>Give it to the client<//>`,
    Sent: may('Accept') && html`<${Button} main busy=${act.busy} onClick=${() => show('accept')}>The client accepts<//>`,
    Accepted: html`<${Button} main onClick=${() => navigate('construction-project', { id: sheet.project.id })}>Go to the project<//>`,
  }[sheet.state];
  const more = html`${!isEmpty && html`<${Button} icon="print" onClick=${() => show('print')}>Print<//>`}
    ${draft && !isEmpty && html`<${Button} icon="plus" onClick=${() => show('item')}>Add work items<//>`}
    ${draft && html`<${Button} onClick=${() => show('rates')}>Percentages and terms<//>`}
    ${sheet.state === 'Sent' && may('Decline') && html`<${Button} onClick=${steps.decline}>The client said no<//>`}
    ${['Sent', 'Declined'].includes(sheet.state) && isMine(store, 'estimate') && html`<${Button} busy=${act.busy} onClick=${steps.revise}>Make a new version<//>`}
    ${sheet.state !== 'Accepted' && html`<${Button} quiet onClick=${() => navigate('construction-project', { id: sheet.project.id })}>Go to the project<//>`}
    ${draft && may('Drop') && html`<${Button} quiet icon="trash" onClick=${steps.drop}>Set aside<//>`}`;
  return html`<${Screen} title=${sheet.title} sub=${html`${[sheet.number, sheet.project.name, sheet.project.client, showDate(sheet.date)].filter(Boolean).join(', ')} <${EstimateTag} state=${sheet.state} />`} main=${main} more=${more}>
    ${sheet.capped && html`<${Notice} tone="wait">There are more work items than can be read at once, so the totals are not complete.<//>`}
    ${sheet.state === 'Declined' && entry.data.EndReason && html`<${Notice} title="The client said no">${entry.data.EndReason}<//>`}
    <${Items} ...${{ sheet, draft }} onAdd=${() => show('item')} onChange=${change} onRemove=${steps.remove} />
    ${!isEmpty && html`<${Columns} min=${340}>
      <${Panel} title="From cost to price"><${Steps} label="From cost to price" rows=${priceSteps(sheet.totals, ratesOf(entry))} /><//>
      <${Panel} title="What the client reads"><${Stack}><p>The client sees the work, the quantities and the prices, never your costs or your profit.</p>
        <p>${sheet.validUntil ? `The price is good until ${showDate(sheet.validUntil)}.` : 'No last day is given for this price.'}</p><p style=${{ whiteSpace: 'pre-line' }}>${sheet.terms || 'No terms are written yet.'}</p><//><//>
    <//>`}
    ${asking === 'item' && html`<${ItemDialog} key=${item?.id ?? 'new'} ...${{ store, run, unitCosts, item }} estimate=${entry} onClose=${() => { hide(); setItem(null); }} />`}
    ${asking === 'rates' && html`<${RatesDialog} ...${{ run }} estimate=${entry} onClose=${hide} onSaved=${(id) => navigate('construction-estimate', { id })} />`}
    ${asking === 'accept' && html`<${AcceptDialog} ...${{ ctx, run, sheet }} onClose=${hide} onSaved=${() => navigate('construction-project', { id: sheet.project.id })} />`}
    ${asking === 'print' && html`<${QuotationPaper} ...${{ store, ctx }} estimate=${sheet.id} onClose=${hide} />`}
  <//>`;
}
