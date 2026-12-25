import { html, Screen, Button, Columns, DataTable, DateInput, Loading, MoneyInput, Notice, Panel, QuantityInput, Row, Stack, Stepper, TextInput, checkMoney, checkQuantity, dec, today, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { billProgress, draftProgress } from '../commands/billing.mjs';
import { contractItems, entriesOf, percentsOf, positionOf } from '../position.mjs';
import { ListTable, NotHere, Steps, php, typed, useProjects } from './common.mjs';
import { StatementPaper, amountRows } from './statement.mjs';

const STEPS = ['Work done', 'Check the amounts', 'Print'];

async function readContract(store, id) {
  const [project, entries, items] = await Promise.all([store.get(id), entriesOf(store, id), contractItems(store, id)]);
  if (!project) return { isMissing: true };
  const before = percentsOf(entries);
  return { project, entries, items: items.map((item) => ({ id: item.id, data: item.data, was: before.get(item.id) ?? 0 })), position: positionOf(entries) };
}

const percentsIn = (percents, items) => items.filter((item) => percents[item.id] !== undefined && percents[item.id] !== '').map((item) => ({ item: item.id, percent: percents[item.id] }));
const checkPercent = (text, was) => (text === undefined || text === '' ? '' : checkQuantity(text, { min: 0, max: 100, places: 2 }) || (typed(text).cmp(dec(was)) < 0 ? `Already billed at ${was}%.` : ''));

/** What the typed percents come to, worked out by the command itself, or why they cannot be billed. */
function useDraft(store, data, { percents, recovery, date }) {
  const key = JSON.stringify([percents, recovery, date]);
  return useLoad(async () => {
    const list = percentsIn(percents, data.items);
    if (list.some(({ item, percent }) => checkPercent(percent, data.items.find((row) => row.id === item).was))) return null;
    const { preview, data: made } = await draftProgress(store, { percents: list, recovery: recovery === '' || checkMoney(recovery) ? undefined : recovery }, { ...data, date });
    return { ...made, ...preview };
  }, [key, data]);
}

function WorkStep({ data, form, draft }) {
  const { percents } = form.values;
  const set = (id) => (value) => form.set((values) => ({ percents: { ...values.percents, [id]: value } }));
  const columns = [
    { key: 'work', title: 'Work', wrap: true, sort: false, value: (item) => `${item.data.ItemNo}. ${item.data.Description}` }, { key: 'contract', title: 'In the contract', type: 'money', total: true, sort: false, value: (item) => item.data.Amount },
    { key: 'was', title: 'Billed so far', sort: false, value: (item) => item.was, render: (item) => html`<span class="num">${item.was}%</span>` },
    { key: 'now', title: 'Done now', sort: false, value: (item) => percents[item.id] ?? item.was, render: (item) => (item.was >= 100 ? 'Finished' : html`<div style=${{ width: '150px', maxWidth: '100%' }}><${QuantityInput} label=${`Percent done, ${item.data.Description}`} hideLabel unit="%" places=${2} max=${100} value=${percents[item.id] ?? String(item.was)} onValue=${set(item.id)} error=${form.errors.percents && checkPercent(percents[item.id], item.was)} /></div>`) },
  ];
  const all = () => form.set({ percents: Object.fromEntries(data.items.map((item) => [item.id, '100'])) });
  return html`<${Stack}>
    <p>Write how much of each work item is done in all, not only since the last billing. What did not move stays as it is.</p>
    <${ListTable} file="work-done" caption="Work done" columns=${columns} rows=${data.items} />
    ${form.errors.percents && html`<p class="error" role="alert">${form.errors.percents}</p>`}
    <${Row}><${Button} quiet onClick=${all}>Everything is finished<//><//>
    <p aria-live="polite">Work done since the last billing: <strong style=${{ fontSize: '1.25rem' }}>${draft.value ? php(draft.value.Gross) : '...'}</strong></p>
  <//>`;
}

const rowsFor = ({ project }, draft) => amountRows({
  toDate: draft.GrossToDate, previous: draft.PreviousGross, gross: draft.Gross, vat: draft.Vat, retentionRate: project.data.RetentionRate, retention: draft.Retention, recovery: draft.Recovery, netBilled: draft.NetBilled,
});

function CheckStep({ data, form, draft }) {
  const { value, error } = draft;
  const { advanceLeft } = data.position;
  if (!value) return error ? html`<${Notice} tone="bad">${error.message}<//>` : html`<${Loading} of=${draft}>${() => null}<//>`;
  return html`<${Columns} min=${340}>
    <${Panel} title="This billing"><${Steps} label="This billing" rows=${rowsFor(data, value)} />${value.Vat > 0 && html`<p class="hint">Of ${php(value.Gross)}, ${php(value.Vat)} is VAT.</p>`}<//>
    <${Panel} title="On the statement"><${Stack}>
      <${DateInput} label="Date" required max=${today()} ...${form.field('date')} />
      <${TextInput} label="Description" placeholder="Left empty: Progress billing and its number" ...${form.field('description')} />
      ${!advanceLeft.isZero() && html`<${MoneyInput} label="Advance taken back in this billing" hint=${`${php(advanceLeft)} of the advance is left. Left empty, the agreed share is taken: ${php(value.Recovery)}.`} ...${form.field('recovery')} />`}
      <p class="hint">After this the client owes ${php(data.position.owed.add(dec(value.NetBilled)))} and holds ${php(data.position.retentionHeld.add(dec(value.Retention)))} of retention.</p>
    <//><//>
  <//>`;
}

export function BillScreen(props) {
  const { store, params } = props;
  const read = useLoad(() => (params.id ? readContract(store, params.id) : null), [store, params.id]);
  if (!params.id) return html`<${PickProject} ...${props} />`;
  if (!read.value) return html`<${Screen} title="Bill the work done"><${Loading} of=${read}>${() => null}<//><//>`;
  if (read.value.isMissing) return html`<${NotHere} title="Bill the work done" what="project" navigate=${props.navigate} />`;
  return html`<${BillForm} key=${params.id} ...${props} data=${read.value} />`;
}

function PickProject({ store, navigate }) {
  const { rows, ...read } = useProjects(store, ['Ongoing', 'Completed']);
  const columns = [{ key: 'title', title: 'Project', wrap: true }, { key: 'sub', title: 'Client', wrap: true }];
  return html`<${Screen} title="Bill the work done" sub="Choose the project."><${Loading} of=${{ ...read, value: rows }}>${() => html`<${DataTable} caption="Projects" columns=${columns} rows=${rows} onOpen=${(row) => navigate('construction-bill', { id: row.id })} empty=${{ title: 'No project can be billed now', body: 'Billing starts when a client accepts a quotation.' }} />`}<//><//>`;
}

function BillForm({ store, ctx, run, navigate, data }) {
  const { project } = data;
  const [step, setStep] = useState(0);
  const [entry, setEntry] = useState('');
  const [printing, setPrinting] = useState(false);
  const form = useForm({
    draft: `construction-bill-${project.id}`, initial: { percents: {}, recovery: '', date: ctx.businessDate, description: '' },
    check: ({ percents, recovery }) => ({ percents: data.items.some((item) => checkPercent(percents[item.id], item.was)) && 'Correct the percents marked in the list.', recovery: checkMoney(recovery) }),
    submit: async ({ percents, recovery, date, description }) => {
      const input = { project: project.id, percents: percentsIn(percents, data.items), date, description, ...(recovery === '' ? {} : { recovery }) };
      const { result } = await run(billProgress, input, { saved: (done) => ({ title: `${php(done.result.netBilled)} billed to the client`, detail: 'If it was a mistake, cancel it from the billings of the project.' }) });
      setEntry(result.id);
      setStep(2);
    },
  });
  const draft = useDraft(store, data, form.values);
  const canGoOn = draft.value && draft.value.Gross > 0;
  const back = () => navigate('construction-project', { id: project.id, tab: 'billings' });
  const main = [
    html`<${Button} main big disabled=${!canGoOn} onClick=${() => setStep(1)}>Check the amounts<//>`,
    html`<${Button} main big busy=${form.busy} hotkey="F9" onClick=${form.submit}>Save the billing<//>`,
    html`<${Button} main big icon="print" onClick=${() => setPrinting(true)}>Print the statement<//>`,
  ][step];
  return html`<${Screen} title="Bill the work done" sub=${[project.data.Name, project.data.ClientName].filter(Boolean).join(', ')} main=${main} more=${html`${step === 1 && html`<${Button} icon="left" onClick=${() => setStep(0)}>Back to the work done<//>`}<${Button} onClick=${back}>Go to the project<//>`}>
    <${Stepper} steps=${STEPS} current=${step} onStep=${step < 2 ? setStep : undefined} />
    ${form.restored && step < 2 && html`<${Notice} tone="info" title="You had started this billing" action=${html`<${Button} quiet icon="undo" onClick=${() => form.reset()}>Start again<//>`}>What you typed is still here.<//>`}
    ${form.failure && html`<${Notice} tone="bad" live title=${form.failure.title}>${[form.failure.detail, form.failure.todo].filter(Boolean).join(' ')}<//>`}
    ${step === 0 && (data.items.length === 0 ? html`<${Notice} tone="wait">This project has no contract yet. The client accepts a quotation first.<//>` : html`<${WorkStep} ...${{ data, form, draft }} />`)}
    ${step === 1 && html`<${CheckStep} ...${{ data, form, draft }} />`}
    ${step === 2 && html`<${Notice} tone="good" title="The billing is saved">Print the statement for the client. Record the payment from the project when it comes.<//>`}
    ${printing && html`<${StatementPaper} ...${{ store, ctx, entry }} onClose=${() => setPrinting(false)} />`}
  <//>`;
}
