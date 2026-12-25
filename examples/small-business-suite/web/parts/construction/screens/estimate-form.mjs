import { html, Dialog, Form, TextInput, DateInput, QuantityInput, Checkbox, Columns, Loading, addDays, checkQuantity, today, useForm, useLoad } from '../../../shell/kit.mjs';
import { createEstimate } from '../commands.mjs';
import { percentOf, rateOf } from './common.mjs';
import { changeRates } from './estimate-steps.mjs';

const RATES = [['overheadRate', 'OverheadRate', 'Indirect cost', 'Office, supervision, permits'], ['contingencyRate', 'ContingencyRate', 'Contingency', 'For what cannot be foreseen'], ['profitRate', 'ProfitRate', 'Profit', '']];
const percents = (data) => ({ ...Object.fromEntries(RATES.map(([key, name]) => [key, data ? percentOf(data[name]) : ''])), stacked: Boolean(data?.Stacked) });
const shares = (values) => ({ ...Object.fromEntries(RATES.map(([key]) => [key, rateOf(values[key])])), stacked: values.stacked });
const checkRates = (values) => Object.fromEntries(RATES.map(([key]) => [key, checkQuantity(values[key], { min: 0, max: 100, places: 2 })]));

const RateFields = ({ form }) => html`<${Columns} min=${150}>${RATES.map(([key, , label, hint]) => html`<${QuantityInput} key=${key} label=${label} hint=${hint} unit="%" places=${2} max=${100} ...${form.field(key)} />`)}<//>
  <${Checkbox} label="Work out each percentage on the amounts before it" hint="Off: each one is a share of the direct cost." ...${form.field('stacked')} />`;

/** Starts a quotation, or a variation order at the percentages of the contract. The percentages of the last quotation are offered. */
export function NewEstimate({ store, ...props }) {
  const last = useLoad(async () => (await store.list('estimate', { where: { Kind: 'Contract' } })).sort((a, b) => (a.data.EstimateDate < b.data.EstimateDate ? 1 : -1))[0]?.data ?? null, []);
  const title = props.kind === 'Variation' ? 'New variation order' : 'New quotation';
  return html`<${Dialog} open title=${title} onClose=${props.onClose}>${last.loading ? html`<${Loading} of=${last}>${() => null}<//>` : html`<${StartForm} ...${props} last=${last.value} />`}<//>`;
}

function StartForm({ ctx, run, project, kind, last, onClose, onSaved }) {
  const isVariation = kind === 'Variation';
  const form = useForm({
    initial: { title: '', date: ctx.businessDate, validUntil: isVariation ? '' : addDays(ctx.businessDate, 30), terms: '', ...percents(last) },
    check: (values) => ({ ...checkRates(values), title: isVariation && !values.title.trim() && 'Write what is added or taken off.' }),
    submit: async ({ title, date, validUntil, terms, ...rates }) => {
      const input = { project: project.id, kind, title: title.trim() || undefined, date, validUntil: validUntil || undefined, terms: terms.trim() || undefined, ...(isVariation ? {} : shares(rates)) };
      const { result } = await run(createEstimate, input, { saved: { title: isVariation ? 'Variation order started' : 'Quotation started', detail: 'Now add the work items.' } });
      onSaved(result.id);
    },
  });
  return html`<${Form} form=${form} submitLabel="Add the work items" onCancel=${onClose}>
    <${TextInput} label="Title" required=${isVariation} placeholder=${isVariation ? 'Perimeter fence' : 'Left empty: Quotation, version 1'} ...${form.field('title')} />
    <${DateInput} label="Date" required max=${today()} ...${form.field('date')} />
    <${DateInput} label="The price is good until" min=${form.values.date} ...${form.field('validUntil')} />
    ${isVariation ? html`<p class="hint">Priced with the percentages of the contract.</p>` : html`<${RateFields} form=${form} />`}
    <${TextInput} label="Terms for the client" multiline placeholder="15 percent on signing, the rest by progress." ...${form.field('terms')} />
  <//>`;
}

/** The percentages, the terms and the dates of a quotation still being made. */
export function RatesDialog({ run, estimate, onClose, onSaved }) {
  const { data } = estimate;
  const form = useForm({
    initial: { validUntil: data.ValidUntil ?? '', terms: data.Terms ?? '', ...percents(data) }, check: checkRates,
    submit: async ({ validUntil, terms, ...rates }) => {
      const { result } = await run(changeRates, { estimate: estimate.id, validUntil: validUntil || undefined, terms: terms.trim() || undefined, ...shares(rates) }, { saved: ({ result: made }) => (made.left > 0 ? { title: 'The next version is started', detail: 'The work items are being priced again and put into it.' } : { title: 'Every work item is priced again', detail: 'It is now the next version.' }) });
      onSaved(result);
    },
  });
  return html`<${Dialog} open title="Percentages and terms" onClose=${onClose}><${Form} form=${form} submitLabel="Price the work again" onCancel=${onClose}>
    <${RateFields} form=${form} />
    <${DateInput} label="The price is good until" min=${data.EstimateDate} ...${form.field('validUntil')} />
    <${TextInput} label="Terms for the client" multiline ...${form.field('terms')} />
  <//><//>`;
}
