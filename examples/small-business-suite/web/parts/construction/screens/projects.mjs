import { html, Screen, Button, Dialog, Form, KeyFigure, KeyFigures, Loading, SearchPicker, Stack, Tabs, TextInput, DateInput, useForm, useList, useLoad, useKept, useState, sum } from '../../../shell/kit.mjs';
import { useWhileReading } from '../../shared/while-reading.mjs';
import { createProject } from '../commands.mjs';
import { projectList } from '../reports.mjs';
import { Bar, ListTable, ProjectTag, isMine, projectState } from './common.mjs';

const GROUPS = { open: ['Bidding', 'Ongoing', 'Completed'], done: ['Closed', 'Lost'] };

export const projectColumns = [
  { key: 'name', title: 'Project', wrap: true, value: (row) => [row.name, row.client].filter(Boolean).join(', '), render: (row) => html`${row.name}<br /><span class="hint">${row.client}</span>` }, { key: 'state', title: 'Status', value: (row) => projectState(row.state), render: ProjectTag },
  { key: 'contract', title: 'Contract', type: 'money', total: true, value: (row) => row.position.contract }, { key: 'percentBilled', title: 'Billed %', type: 'number' },
  { key: 'owed', title: 'Client owes', type: 'money', total: true, value: (row) => row.position.owed }, { key: 'spent', title: 'Cost and budget', sort: false, value: (row) => row.cost, render: (row) => html`<${Bar} part=${row.cost} whole=${row.budget} />` },
];

export function ProjectsScreen({ store, run, navigate }) {
  const read = useLoad(() => projectList(store), [store]);
  const [tab, setTab] = useKept('tab', 'open');
  const [adding, setAdding] = useState(false);
  const rows = read.value?.rows ?? [];
  const inTab = (id) => rows.filter((row) => GROUPS[id].includes(row.state));
  const going = rows.filter((row) => row.state === 'Ongoing');
  const total = (list, field) => sum(list.map((row) => row.position[field]));
  return html`<${Screen} title="Projects" sub="From the quotation to the last payment." main=${isMine(store, 'project') && html`<${Button} main icon="plus" onClick=${() => setAdding(true)}>New project<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${rows.length > 0 && !read.value.capped && html`<${KeyFigures} label="All projects">
        <${KeyFigure} label="Ongoing projects" value=${going.length} /><${KeyFigure} label="Their contracts" type="money" value=${total(going, 'contract')} />
        <${KeyFigure} label="Clients owe" type="money" value=${total(rows, 'owed')} onClick=${() => navigate('reports-project-receivables')} /><${KeyFigure} label="Retention held by clients" type="money" value=${total(rows, 'retentionHeld')} />
      <//>`}
      <${Tabs} label="Projects" value=${tab} onValue=${setTab} tabs=${[{ id: 'open', title: 'Current', count: inTab('open').length }, { id: 'done', title: 'Closed or not won', count: inTab('done').length }]}>
        <${ListTable} key=${tab} file="projects" caption="Projects" columns=${projectColumns} rows=${inTab(tab)} capped=${read.value.capped} onOpen=${(row) => navigate('construction-project', { id: row.id })}
          empty=${{ title: tab === 'open' ? 'No projects yet' : 'No closed projects', body: tab === 'open' ? 'A project starts with a name and a client. Then you make the quotation.' : 'A project comes here when it is closed or the bid was not won.' }} />
      <//>
    <//>`}<//>
    ${adding && html`<${NewProject} ...${{ store, run }} onClose=${() => setAdding(false)} onSaved=${(id) => navigate('construction-project', { id })} />`}
  <//>`;
}

const clientName = ({ Company, FirstName, LastName }) => Company || [FirstName, LastName].filter(Boolean).join(' ');

function NewProject({ store, run, onClose, onSaved }) {
  const clients = useList(store, 'customer', { state: 'Active' });
  const find = useWhileReading(clients);
  const form = useForm({
    draft: 'construction-project', initial: { name: '', customer: '', newClient: '', phone: '', address: '', location: '', scope: '', targetDate: '' },
    check: ({ name, customer, newClient }) => ({ name: !name.trim() && 'Write the name of the project.', customer: !customer && !newClient.trim() && 'Choose the client, or type a new name.' }),
    submit: async ({ customer, newClient, phone, address, ...values }) => {
      const client = customer ? { id: customer } : { LastName: newClient.trim(), Phone: phone.trim() || undefined, Address: address.trim() || undefined };
      const { result } = await run(createProject, { ...values, customer: client }, { saved: { title: `${values.name.trim()} is added`, detail: 'Next, make the quotation.' } });
      onSaved(result.id);
    },
  });
  const { newClient } = form.values;
  return html`<${Dialog} open title="New project" onClose=${onClose}><${Form} form=${form} submitLabel="Add the project" onCancel=${onClose}>
    <${TextInput} label="Name of the project" required placeholder="Two-storey house, Dao" ...${form.field('name')} />
    ${newClient ? html`<${TextInput} label="New client" required ...${form.field('newClient')} /><${TextInput} label="Phone" type="tel" ...${form.field('phone')} /><${TextInput} label="Address of the client" ...${form.field('address')} />`
      : html`<${SearchPicker} label="Client" required options=${clients.rows.map(({ id, data }) => ({ id, title: clientName(data), sub: data.Phone }))} find=${find} create=${{ label: 'Add new client', onCreate: (text) => form.set({ newClient: text, customer: '' }) }} ...${form.field('customer')} error=${form.errors.customer} />`}
    <${TextInput} label="Where the work is" ...${form.field('location')} />
    <${TextInput} label="What will be built" multiline ...${form.field('scope')} />
    <${DateInput} label="Should be finished by" ...${form.field('targetDate')} />
  <//><//>`;
}
