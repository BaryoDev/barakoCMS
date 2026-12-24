import { html, Screen, Button, DateInput, Dialog, Form, Loading, MoneyInput, TextInput, checkMoney, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { addWorker, setDayRate } from '../commands.mjs';
import { ListTable, isMine, php } from './common.mjs';

async function readWorkers(store, today) {
  const [workers, rates] = await Promise.all([store.list('worker'), store.list('workerRate')]);
  return workers.map(({ id, data }) => {
    const own = rates.map((rate) => rate.data).filter((rate) => rate.Worker === id).sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1));
    const now = own.find((rate) => rate.EffectiveFrom <= today);
    return { id, name: data.Name, trade: data.Trade ?? '', rate: now?.DayRate ?? null, from: now?.EffectiveFrom ?? '', next: own.filter((rate) => rate.EffectiveFrom > today).at(-1) };
  });
}

const columns = [{ key: 'name', title: 'Name' }, { key: 'trade', title: 'Trade' }, { key: 'rate', title: 'Day rate', type: 'money' }, { key: 'from', title: 'Since', type: 'date' }];

function WorkerDialog({ ctx, run, worker, onClose }) {
  const form = useForm({
    initial: { name: '', trade: '', dayRate: '', from: ctx.businessDate }, check: ({ name, dayRate }) => ({ name: !worker && !name.trim() && 'Write the name.', dayRate: checkMoney(dayRate, { required: true, min: '0.01' }) }),
    submit: async ({ name, trade, dayRate, from }) => {
      if (worker) await run(setDayRate, { worker: worker.id, dayRate, from }, { saved: { title: `${worker.name}: ${php(dayRate)} a day`, detail: 'Days already posted keep the rate they had.' } });
      else await run(addWorker, { name, trade, dayRate, from }, { saved: `${name.trim()} is added at ${php(dayRate)} a day` });
      onClose();
    },
  });
  return html`<${Dialog} open title=${worker ? `Day rate of ${worker.name}` : 'Add a worker'} onClose=${onClose}><${Form} form=${form} submitLabel=${worker ? 'Save the new rate' : 'Add the worker'} onCancel=${onClose}>
    ${!worker && html`<${TextInput} label="Name" required ...${form.field('name')} /><${TextInput} label="Trade" placeholder="Mason" ...${form.field('trade')} />`}
    <${MoneyInput} label="Day rate" required hint=${worker && worker.rate !== null ? `Now ${php(worker.rate)}.` : undefined} ...${form.field('dayRate')} />
    <${DateInput} label="From" required ...${form.field('from')} />
  <//><//>`;
}

export function WorkersScreen({ store, ctx, run }) {
  const read = useLoad(() => readWorkers(store, ctx.businessDate), [store, ctx.businessDate]);
  const [editing, setEditing] = useState(null);
  const may = isMine(store, 'worker');
  const mayRate = isMine(store, 'workerRate');
  return html`<${Screen} title="Workers" sub="Who works on the sites, and the pay for one day." main=${may && mayRate && html`<${Button} main icon="plus" onClick=${() => setEditing({})}>Add a worker<//>`}>
    <${Loading} of=${read}>${({ value }) => html`<${ListTable} file="workers" caption="Workers" columns=${columns} rows=${value} sort="name" onOpen=${mayRate ? (worker) => setEditing({ worker }) : undefined} openLabel="New day rate for" empty=${{ title: 'No workers yet', body: 'Add each worker with a day rate. Then post their days under Post costs.' }} />`}<//>
    ${editing && html`<${WorkerDialog} ...${{ ctx, run }} worker=${editing.worker} onClose=${() => setEditing(null)} />`}
  <//>`;
}
