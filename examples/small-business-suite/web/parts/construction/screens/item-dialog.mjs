import { html, Dialog, Form, TextInput, MoneyInput, QuantityInput, SearchPicker, Choice, Columns, checkMoney, checkQuantity, parseQuantity, useForm, dec } from '../../../shell/kit.mjs';
import { addItems } from '../commands.mjs';
import { Steps, percentOf, php, typed } from './common.mjs';
import { changeItem, priceSteps } from './estimate-steps.mjs';

const COSTS = ['material', 'labour', 'equipment', 'subcontract'];
const LABELS = { material: 'Materials', labour: 'Labour', equipment: 'Equipment', subcontract: 'Subcontractor' };
const DIVISIONS = ['General requirements', 'Earthworks', 'Concrete works', 'Masonry', 'Metal works', 'Carpentry', 'Roofing', 'Finishes', 'Doors and windows', 'Electrical', 'Plumbing', 'Site works'];
// A variation order may take work off. How much may go is checked against what is billed when the client accepts it.
const leastOf = (isVariation) => (isVariation ? -999999999 : 0);
const howMuch = ({ qty }) => dec(parseQuantity(qty, { allowNegative: true }).value || 0);
const BLANK = { from: 'list', unitCost: '', division: '', description: '', unit: '', qty: '', material: '', labour: '', equipment: '', subcontract: '' };

const valuesOf = ({ data }) => ({
  from: data.UnitCost ? 'list' : 'own', unitCost: data.UnitCost ?? '', division: data.Division, description: data.Description, unit: data.Unit, qty: String(data.Qty),
  material: String(data.UnitMaterial || ''), labour: String(data.UnitLabour || ''), equipment: String(data.UnitEquipment || ''), subcontract: String(data.UnitSubcontract || ''),
});

const costsOf = (values, buildUp) => (values.from === 'list'
  ? { material: buildUp?.data.MaterialCost ?? 0, labour: buildUp?.data.LabourCost ?? 0, equipment: buildUp?.data.EquipmentCost ?? 0, subcontract: 0 }
  : Object.fromEntries(COSTS.map((name) => [name, typed(values[name])])));

/** What one work item comes to, by the same formulas the records use. */
function priceOf(store, { data }, values, buildUp) {
  const costs = costsOf(values, buildUp);
  const qty = howMuch(values);
  const priced = store.preview('estimateItem', {
    UnitMaterial: dec(costs.material).toNumber(), UnitLabour: dec(costs.labour).toNumber(), UnitEquipment: dec(costs.equipment).toNumber(), UnitSubcontract: dec(costs.subcontract).toNumber(), Qty: qty.toNumber(),
    OverheadRate: data.OverheadRate, ContingencyRate: data.ContingencyRate, ProfitRate: data.ProfitRate, VatRate: data.VatRate, Stacked: Boolean(data.Stacked),
  });
  return { direct: priced.UnitDirect, overhead: priced.UnitOverhead, contingency: priced.UnitContingency, profit: priced.UnitProfit, vat: priced.UnitVat, total: priced.UnitPrice, amount: priced.Amount };
}

export const ratesOf = ({ data }) => ({ overhead: percentOf(data.OverheadRate), contingency: percentOf(data.ContingencyRate), profit: percentOf(data.ProfitRate), vat: percentOf(data.VatRate), stacked: Boolean(data.Stacked) });

function check(isVariation) {
  return (values) => {
    const qty = checkQuantity(values.qty, { required: true, allowNegative: isVariation, min: leastOf(isVariation) });
    const none = values.from === 'own' && COSTS.every((name) => typed(values[name]).isZero());
    return {
      unitCost: values.from === 'list' && !values.unitCost && 'Choose the work, or write your own cost.', division: !values.division && 'Choose the part of the work.', description: !values.description.trim() && 'Write what the work is.',
      unit: !values.unit.trim() && 'Write the unit.', qty: qty || (howMuch(values).isZero() && 'Write how much.'), ...(values.from === 'own' && Object.fromEntries(COSTS.map((name) => [name, checkMoney(values[name])]))), ...(none && { material: 'Write what one unit costs.' }),
    };
  };
}

/** Adds one work item after another, or changes one. The price shows while typing. */
export function ItemDialog({ store, run, estimate, item, unitCosts, onClose }) {
  const isVariation = estimate.data.Kind === 'Variation';
  const form = useForm({
    draft: item ? null : `construction-item-${estimate.id}`, initial: item ? valuesOf(item) : { ...BLANK, from: unitCosts.length > 0 ? 'list' : 'own' }, check: check(isVariation),
    submit: async ({ from, unitCost, ...values }) => {
      const { division, description, unit, qty, ...costs } = values;
      const change = { division, description: description.trim(), unit: unit.trim(), qty, ...(from === 'list' ? { unitCost } : costs) };
      if (item) { await run(changeItem, { item: item.id, change }, { saved: `${change.description} is changed` }); onClose(); return; }
      await run(addItems, { estimate: estimate.id, items: [change] }, { saved: { title: `${change.description} is added`, detail: 'Add the next one, or press Done.' } });
    },
  });
  const { values } = form;
  const buildUp = unitCosts.find((entry) => entry.id === values.unitCost);
  const price = priceOf(store, estimate, values, buildUp);
  const pick = (id) => {
    const found = unitCosts.find((entry) => entry.id === id);
    form.set({ unitCost: id, ...(found && { description: found.data.Name, unit: found.data.Unit, division: found.data.Division || values.division }) });
  };
  const divisions = [...new Set([values.division, ...unitCosts.map((entry) => entry.data.Division), ...DIVISIONS].filter(Boolean))].map((name) => ({ id: name, title: name }));
  return html`<${Dialog} open size="large" title=${item ? `Change item ${item.data.ItemNo}` : 'Add work items'} onClose=${onClose}><${Form} form=${form} submitLabel=${item ? 'Save the change' : 'Add the work item'} onCancel=${onClose} cancelLabel=${item ? 'Cancel' : 'Done'}>
    <${Choice} label="Cost of one unit" options=${[{ value: 'list', label: 'From the unit cost list' }, { value: 'own', label: 'Write it here' }]} ...${form.field('from')} />
    ${values.from === 'list' && html`<${SearchPicker} label="Work" required placeholder="Type part of the name" options=${unitCosts.map(({ id, data }) => ({ id, title: data.Name, sub: `${data.Code}, by the ${data.Unit}`, aside: php(data.DirectCost) }))} ...${form.field('unitCost')} onValue=${pick} />`}
    ${values.from === 'own' && html`<${Columns} min=${160}>${COSTS.map((name) => html`<${MoneyInput} key=${name} label=${LABELS[name]} ...${form.field(name)} />`)}<//>`}
    <${TextInput} label="Work, as the client reads it" required ...${form.field('description')} />
    <${Columns} min=${160}>
      <${QuantityInput} label="How much" required min=${leastOf(isVariation)} hint=${isVariation ? 'Below zero takes work off the contract.' : undefined} ...${form.field('qty')} /><${TextInput} label="Unit" required placeholder="sq m" ...${form.field('unit')} />
    <//>
    <${SearchPicker} label="Part of the work" required options=${divisions} create=${{ label: 'Add new part', onCreate: (text) => form.set({ division: text }) }} ...${form.field('division')} />
    <details><summary>Price of one unit: <strong>${php(price.total)}</strong></summary><${Steps} label="Price of one unit" rows=${priceSteps(price, ratesOf(estimate))} /></details>
    <p aria-live="polite">This item comes to <strong style=${{ fontSize: '1.25rem' }}>${php(price.amount)}</strong></p>
  <//><//>`;
}
