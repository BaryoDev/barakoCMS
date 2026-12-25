import { html, Screen, Checkbox, Choice, Columns, DateInput, Empty, Form, Loading, MoneyInput, Notice, Panel, QuantityInput, SearchPicker, Select, Stack, TextInput, Button, addDays, checkQuantity, money, useForm, useLoad, useState, showDate } from '../../../shell/kit.mjs';
import { addCost, addLabourDay } from '../commands.mjs';
import { SupplierDialog } from '../../inventory/screens/suppliers.mjs';
import { contractItems } from '../position.mjs';
import { vatRateOn } from '../commands/common.mjs';
import { COST_KINDS, PAID_FROM, optionsOf, php, plural, typed, useProjects } from './common.mjs';
import { CashDrawer, useLargeCost, useShift } from './cash.mjs';
import { CostList } from './cost-list.mjs';
import { SupplierPicker, useSuppliers } from './supplier.mjs';

const EXAMPLES = { Material: 'Cement', Equipment: 'Concrete mixer, 2 days', Subcontract: 'Electrical rough-in', Other: 'Barangay clearance' };
const PARTIES = { Material: 'Bought from', Equipment: 'Rented from', Subcontract: 'Subcontractor', Other: 'Paid to' };
const OFFICE_SOURCES = ['Payable', 'Cash', 'Bank', 'EWallet'];

const itemOptions = (items) => [{ value: '', label: 'Not for one work item' }, ...items.map(({ id, data }) => ({ value: id, label: `${data.ItemNo}. ${data.Description}` }))];

/** Workers with the rate in force on a day. */
async function readWorkers(store, date) {
  const [workers, rates] = await Promise.all([store.list('worker'), store.list('workerRate')]);
  const rateOf = (id) => rates.map((rate) => rate.data).filter((rate) => rate.Worker === id && rate.EffectiveFrom <= date).sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1))[0]?.DayRate ?? null;
  return workers.filter((worker) => !worker.data.Inactive).map(({ id, data }) => ({ id, name: data.Name, trade: data.Trade ?? '', rate: rateOf(id) })).sort((a, b) => a.name.localeCompare(b.name));
}

/** Keeps the project, the date and how it is paid for the next line, so a pile of receipts goes fast. */
function CostForm({ store, ctx, run, large, drawer, kind, project, date, items }) {
  const vat = useLoad(() => vatRateOn(store, date), [store, date]);
  const suppliers = useSuppliers(store);
  const [fresh, setFresh] = useState(null);
  const whole = (values) => typed(values.qty).mul(typed(values.rate)).round(2);
  const blank = { description: '', party: '', supplier: '', qty: '1', unit: '', rate: '', reference: '' };
  const form = useForm({
    draft: `construction-cost-${kind}`, initial: { ...blank, workItem: '', paidFrom: 'Payable', hasVat: false }, after: 'keep',
    check: ({ description, qty, paidFrom, supplier }) => ({ description: !description.trim() && 'Write what it is.', supplier: paidFrom === 'Payable' && !supplier && 'Choose who is paid later.', qty: checkQuantity(qty, { required: true, min: 0 }) }),
    submit: async ({ hasVat, ...values }) => {
      const input = { ...values, supplier: values.paidFrom === 'Payable' ? values.supplier : undefined, project, kind, date, workItem: values.workItem || undefined, vatRate: hasVat ? vat.value : 0, priceIncludesVat: true };
      await large.pay(addCost, input, { total: whole(values), saved: ({ result }) => ({ title: `${values.description.trim()} posted, ${php(result.paid)}`, detail: 'To undo it, open it in the list below and take it back.' }) });
      form.set(blank);
    },
  });
  return html`<${Form} form=${form} submitLabel="Post the cost" hotkey="F9">
    <${TextInput} label="What" required placeholder=${EXAMPLES[kind]} ...${form.field('description')} />
    <${Columns} min=${150}><${QuantityInput} label="Quantity" required ...${form.field('qty')} /><${TextInput} label="Unit" placeholder="bag" ...${form.field('unit')} /><${MoneyInput} label="Price of one" required ...${form.field('rate')} /><//>
    <p aria-live="polite">Comes to <strong>${php(whole(form.values))}</strong></p>
    <${Select} label="For the work item" options=${itemOptions(items)} ...${form.field('workItem')} />
    <${Select} label="Paid from" required options=${optionsOf(PAID_FROM, OFFICE_SOURCES)} ...${form.field('paidFrom')} />
    ${form.values.paidFrom === 'Payable' ? html`<${SupplierPicker} label=${PARTIES[kind]} ...${{ suppliers, date }} onNew=${setFresh} ...${form.field('supplier')} />` : html`<${TextInput} label=${PARTIES[kind]} ...${form.field('party')} />`}
    <${CashDrawer} drawer=${drawer} means=${form.values.paidFrom} />${large.hint(form.values.paidFrom, whole(form.values))}
    <${TextInput} label="Bill or reference number" ...${form.field('reference')} />
    ${vat.value > 0 && html`<${Checkbox} label="The supplier's bill shows VAT" hint="The VAT in the price is then kept apart from the cost." ...${form.field('hasVat')} />`}
  <//>
  ${fresh !== null && html`<${SupplierDialog} ...${{ store, ctx, run }} name=${fresh} onSaved=${(id) => { suppliers.reload(); form.set({ supplier: id }); }} onClose=${() => setFresh(null)} />`}`;
}

function LabourForm({ store, large, drawer, project, date, items, navigate }) {
  const read = useLoad(() => readWorkers(store, date), [store, date]);
  const form = useForm({
    draft: 'construction-labour', initial: { days: {}, overtime: false, workItem: '', paidFrom: 'Wages' }, after: 'keep',
    check: ({ days }) => ({ days: Object.values(days).every((value) => typed(value).isZero()) && 'Mark who worked.' }),
    submit: async ({ days, overtime, workItem, paidFrom }) => {
      const rows = Object.entries(days).filter(([, value]) => !typed(value).isZero()).map(([worker, value]) => ({ worker, days: value, overtime, workItem: workItem || undefined }));
      await large.pay(addLabourDay, { project, date, paidFrom, rows }, { total, saved: ({ result }) => ({ title: `${plural(rows.length, 'worker')} posted, ${php(result.cost)}`, detail: `For ${showDate(date)}. To undo one, open it in the list below and take it back.` }) });
      form.set({ days: {}, overtime: false });
    },
  });
  const workers = read.value ?? [];
  const { days } = form.values;
  const set = (id, value) => form.set((values) => ({ days: { ...values.days, [id]: value } }));
  const total = workers.reduce((sum, worker) => sum.add(typed(days[worker.id]).mul(typed(worker.rate ?? 0)).round(2)), typed(0));
  const whole = () => form.set({ days: Object.fromEntries(workers.filter((worker) => worker.rate !== null).map((worker) => [worker.id, '1'])) });
  if (read.value && workers.length === 0) return html`<${Empty} title="No workers yet" body="Add each worker with a day rate first." action=${html`<${Button} onClick=${() => navigate('construction-workers')}>Go to the workers<//>`} />`;
  return html`<${Loading} of=${read}>${() => html`<${Form} form=${form} submitLabel=${total.isZero() ? 'Post the day of labour' : `Post ${php(total)} of labour`} hotkey="F9" more=${html`<${Button} quiet onClick=${whole}>Everyone, a whole day<//>`}>
    <div role="group" aria-label="Who worked, and how long">${workers.map((worker) => html`<div key=${worker.id} style=${{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between', gap: '8px', padding: '8px 0', borderBottom: '1px solid var(--line)' }}>
      <span style=${{ flex: '1 1 160px', minWidth: 0 }}><strong>${worker.name}</strong><br /><span class="hint">${[worker.trade, worker.rate === null ? 'no day rate yet' : `${money(worker.rate)} a day`].filter(Boolean).join(', ')}</span></span>
      <div style=${{ width: '220px', maxWidth: '100%' }}><${QuantityInput} label=${`Days of ${worker.name}`} hideLabel buttons step="0.5" unit="day" places=${2} min=${0} disabled=${worker.rate === null} value=${days[worker.id] ?? ''} onValue=${(value) => set(worker.id, value)} /></div>
    </div>`)}</div>
    ${form.errors.days && html`<p class="error" role="alert">${form.errors.days}</p>`}
    <${Select} label="For the work item" options=${itemOptions(items)} ...${form.field('workItem')} />
    <${Select} label="Paid from" required options=${optionsOf(PAID_FROM, ['Wages', 'Cash', 'Bank'])} ...${form.field('paidFrom')} />
    <${CashDrawer} drawer=${drawer} means=${form.values.paidFrom} />${large.hint(form.values.paidFrom, total)}
    <${Checkbox} label="This is overtime, on top of their day" ...${form.field('overtime')} />
  <//>`}<//>`;
}

export function CostsScreen({ store, ctx, run, navigate, params }) {
  const projects = useProjects(store, ['Ongoing', 'Completed']);
  const [project, setProject] = useState(params.id ?? '');
  const [date, setDate] = useState(ctx.businessDate);
  const [kind, setKind] = useState('Material');
  const only = projects.rows.length === 1 ? projects.rows[0].id : '';
  const chosen = project || only;
  const items = useLoad(() => (chosen ? contractItems(store, chosen) : []), [store, chosen]);
  const drawer = useShift(store, ctx);
  const large = useLargeCost({ store, ctx, run });
  const given = { store, ctx, run, large, drawer, project: chosen, date, items: items.value ?? [], navigate };
  return html`<${Screen} title="Post costs" sub="What was used or paid for a project, as it comes.">
    <${Loading} of=${{ ...projects, value: projects.value }}>${() => (projects.rows.length === 0 ? html`<${Empty} title="No ongoing project" body="Costs are posted to a project whose quotation was accepted." />` : html`<${Stack}>
      <${Columns} min=${260}><${SearchPicker} label="Project" required value=${chosen} onValue=${setProject} options=${projects.rows} /><${DateInput} label="Date of the cost" buttons max=${ctx.businessDate} value=${date} onValue=${setDate} /><//>
      <${Choice} label="Kind of cost" value=${kind} onValue=${setKind} options=${optionsOf(COST_KINDS)} />
      ${!chosen ? html`<${Notice}>Choose the project first.<//>` : kind === 'Labour' ? html`<${LabourForm} ...${given} />` : html`<${CostForm} key=${kind} ...${given} kind=${kind} />`}
      ${chosen && html`<${Panel} title=${`Posted for ${showDate(date)}`}><${CostList} ...${{ store, ctx, run }} project=${chosen} from=${date} to=${date} file="costs-of-the-day" empty=${{ title: 'Nothing posted for this day yet' }} /><//>`}
    <//>`)}<//>
    ${large.box}
  <//>`;
}
