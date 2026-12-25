import { html, Screen, Button, Columns, Form, Loading, MoneyInput, Panel, QuantityInput, Row, Stack, TextInput, checkMoney, checkQuantity, useForm, useLoad } from '../../../shell/kit.mjs';
import { buildUp } from '../costing.mjs';
import { saveUnitCost } from '../commands.mjs';
import { unitCostList } from '../reports.mjs';
import { ListTable, NotHere, Steps, isMine, percentOf, php, rateOf, typed } from './common.mjs';

const columns = [
  { key: 'name', title: 'Work', wrap: true }, { key: 'code', title: 'Code' }, { key: 'division', title: 'Part of the work' }, { key: 'unit', title: 'Unit' }, { key: 'material', title: 'Materials', type: 'money' }, { key: 'labour', title: 'Labour', type: 'money' },
  { key: 'equipment', title: 'Equipment', type: 'money' }, { key: 'direct', title: 'Cost of one', type: 'money' }, { key: 'date', title: 'Since', type: 'date' },
];

export function UnitCostsScreen({ store, navigate }) {
  const read = useLoad(() => unitCostList(store), [store]);
  return html`<${Screen} title="Unit costs" sub="What one unit of each kind of work costs you, from its materials, crew and equipment."
    main=${isMine(store, 'unitCost') && html`<${Button} main icon="plus" onClick=${() => navigate('construction-unit-cost')}>New unit cost<//>`}>
    <${Loading} of=${read}>${({ value }) => html`<${ListTable} file="unit-costs" caption="Unit costs" columns=${columns} rows=${value.rows} sort="name" capped=${value.capped} onOpen=${(row) => navigate('construction-unit-cost', { id: row.id })} empty=${{ title: 'No unit costs yet', body: 'Work one out once and use it in every quotation.' }} />`}<//>
  <//>`;
}

const GROUPS = [
  { field: 'materials', name: 'Materials', title: 'Materials for one unit', add: 'Add a material', unit: 'bag', hasWaste: true }, { field: 'labour', name: 'Labour', title: 'Crew for a day', add: 'Add a worker', unit: 'day' }, { field: 'equipment', name: 'Equipment', title: 'Equipment for a day', add: 'Add equipment', unit: 'day' },
];
const newLine = (id, unit = '') => ({ id, name: '', unit, qty: '', waste: '', rate: '' });
const used = (lines) => lines.filter((line) => line.name.trim() || line.qty || line.rate);

const typedLines = (lines = [], ctx) => lines.map((line) => ({ id: ctx.id(), name: line.Name, unit: line.Unit, qty: String(line.Qty), waste: line.Waste ? String(line.Waste) : '', rate: String(line.Rate) }));
const valuesOf = (data, ctx) => ({
  code: data.Code, name: data.Name, division: data.Division ?? '', unit: data.Unit, output: String(data.Output), minorTools: data.MinorTools ? percentOf(data.MinorTools) : '', note: '',
  materials: typedLines(data.Materials, ctx), labour: typedLines(data.Labour, ctx), equipment: typedLines(data.Equipment, ctx),
});

/** The build-up as typed, with the same arithmetic the saved one is checked by. */
function priced(values) {
  const lines = (list) => used(list).map((line) => ({ Qty: typed(line.qty).toString(), Waste: typed(line.waste).toString(), Rate: typed(line.rate).toString() }));
  const output = typed(values.output).isZero() ? '1' : typed(values.output).toString();
  return buildUp({ Output: output, MinorTools: rateOf(values.minorTools), Materials: lines(values.materials), Labour: lines(values.labour), Equipment: lines(values.equipment) });
}

function lineProblem(lines, title) {
  const bad = used(lines).find((line) => !line.name.trim() || checkQuantity(line.qty, { required: true, min: 0 }) || checkMoney(line.rate, { required: true }) || checkQuantity(line.waste, { min: 0 }));
  return bad && (bad.name.trim() ? `${bad.name.trim()}: write the quantity and the price.` : `Write a name on every line of ${title.toLowerCase()}.`);
}

function check(values) {
  const own = Object.fromEntries(GROUPS.map(({ field, title }) => [field, lineProblem(values[field], title)]));
  const none = GROUPS.every(({ field }) => used(values[field]).length === 0);
  return {
    name: !values.name.trim() && 'Write what the work is.', code: !values.code.trim() && 'Write a short code.', unit: !values.unit.trim() && 'Write the unit.', output: checkQuantity(values.output, { required: true, min: 0 }) || (typed(values.output).isZero() && 'Write how much a crew does in a day.'),
    minorTools: checkQuantity(values.minorTools, { min: 0, max: 100, places: 2 }), ...own, ...(none && { materials: 'Add at least one material, worker or piece of equipment.' }),
  };
}

function Lines({ form, ctx, group }) {
  const { field, title, add, unit, hasWaste } = group;
  const lines = form.values[field];
  const put = (make) => form.set((values) => ({ [field]: make(values[field]) }));
  const set = (id, name) => (value) => put((list) => list.map((line) => (line.id === id ? { ...line, [name]: value } : line)));
  const box = (grow, input) => html`<div style=${{ flex: grow, minWidth: 0 }}>${input}</div>`;
  return html`<${Panel} title=${title}><${Stack} tight>
    ${lines.map((line, index) => html`<div key=${line.id} role="group" aria-label=${`${title}, line ${index + 1}`} style=${{ display: 'flex', flexWrap: 'wrap', gap: '8px', alignItems: 'end' }}>
      ${box('3 1 180px', html`<${TextInput} label="Name" value=${line.name} onValue=${set(line.id, 'name')} />`)}
      ${box('1 1 90px', html`<${QuantityInput} label="Quantity" places=${4} value=${line.qty} onValue=${set(line.id, 'qty')} />`)}
      ${box('1 1 80px', html`<${TextInput} label="Unit" placeholder=${unit} value=${line.unit} onValue=${set(line.id, 'unit')} />`)}
      ${hasWaste && box('1 1 90px', html`<${QuantityInput} label="Waste %" places=${2} value=${line.waste} onValue=${set(line.id, 'waste')} />`)}
      ${box('1 1 130px', html`<${MoneyInput} label="Price of one" value=${line.rate} onValue=${set(line.id, 'rate')} />`)}
      <${Button} quiet icon="trash" aria-label=${`Remove ${line.name || `line ${index + 1}`}`} onClick=${() => put((list) => list.filter((other) => other.id !== line.id))} />
    </div>`)}
    ${form.errors[field] && html`<p class="error" role="alert">${form.errors[field]}</p>`}
    <${Row}><${Button} quiet icon="plus" onClick=${() => put((list) => [...list, newLine(ctx.id(), hasWaste ? '' : unit)])}>${add}<//><//>
  <//><//>`;
}

export function UnitCostScreen({ store, ctx, run, navigate, params }) {
  const read = useLoad(async () => (params.id ? (await store.get(params.id))?.data ?? { isMissing: true } : false), [store, params.id]);
  if (read.value === null) return html`<${Screen} title="Unit cost"><${Loading} of=${read}>${() => null}<//><//>`;
  if (read.value.isMissing) return html`<${NotHere} title="Unit cost" what="unit cost" navigate=${navigate} to="construction-unit-costs" list="All unit costs" />`;
  return html`<${UnitCostForm} key=${params.id ?? 'new'} ...${{ store, ctx, run, navigate }} data=${read.value || null} />`;
}

function UnitCostForm({ store, ctx, run, navigate, data }) {
  const form = useForm({
    draft: `construction-unit-cost-${data?.Code ?? 'new'}`, check,
    initial: data ? valuesOf(data, ctx) : { code: '', name: '', division: '', unit: '', output: '1', minorTools: '', note: '', materials: [newLine('m1')], labour: [newLine('l1', 'day')], equipment: [] },
    submit: async ({ minorTools, materials, labour, equipment, ...values }) => {
      const lines = (list) => used(list).map(({ id, unit, ...line }) => ({ ...line, unit: unit.trim() || 'unit', waste: line.waste || undefined }));
      await run(saveUnitCost, { ...values, minorTools: rateOf(minorTools), materials: lines(materials), labour: lines(labour), equipment: lines(equipment) }, {
        saved: ({ result }) => ({ title: `${values.name.trim()} costs ${php(result.directCost)} for one ${values.unit.trim()}`, detail: data ? 'New quotations use this cost. Those already made keep theirs.' : 'It can be used in quotations now.' }),
      });
      navigate('construction-unit-costs', {}, { fresh: !data });
    },
  });
  const { values } = form;
  const cost = priced(values);
  const perUnit = values.unit.trim() || 'unit';
  const may = isMine(store, 'unitCost');
  return html`<${Screen} title=${data ? data.Name : 'New unit cost'} sub="A crew does an amount of work in a day. Its pay and the equipment are shared over that amount." more=${html`<${Button} icon="left" onClick=${() => navigate('construction-unit-costs')}>All unit costs<//>`}>
    <${Form} form=${form} submitLabel=${data ? 'Save the new cost' : 'Save the unit cost'} hotkey="F9" onCancel=${() => navigate('construction-unit-costs')} ...${may ? {} : { more: html`<span class="hint">You can look at this but not change it.</span>` }}>
      <${TextInput} label="Work" required placeholder="Hollow block wall, 100 mm" ...${form.field('name')} />
      <${Columns} min=${150}><${TextInput} label="Code" required disabled=${Boolean(data)} ...${form.field('code')} /><${TextInput} label="Unit" required placeholder="sq m" ...${form.field('unit')} /><${TextInput} label="Part of the work" placeholder="Masonry" ...${form.field('division')} /><//>
      ${GROUPS.map((group) => html`<${Lines} key=${group.field} ...${{ form, ctx, group }} />`)}
      <${Columns} min=${200}><${QuantityInput} label=${`How much the crew does in a day`} unit=${perUnit} required hint="The crew and the equipment above are shared over this." ...${form.field('output')} /><${QuantityInput} label="Small tools" unit="%" places=${2} hint="A share of the labour, for spades, trowels and the like." ...${form.field('minorTools')} /><//>
      <${Panel} title=${`Cost of one ${perUnit}`}><${Steps} label="Cost of one unit" rows=${[{ label: 'Materials', value: cost.MaterialCost }, { label: 'Labour', value: cost.LabourCost }, { label: 'Equipment and small tools', value: cost.EquipmentCost }, { label: `One ${perUnit}`, value: typed(String(cost.MaterialCost)).add(typed(String(cost.LabourCost))).add(typed(String(cost.EquipmentCost))), strong: true }]} /><//>
      <${TextInput} label="Note" ...${form.field('note')} />
    <//>
  <//>`;
}
