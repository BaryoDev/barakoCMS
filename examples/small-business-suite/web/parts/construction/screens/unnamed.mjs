import { html, Screen, Button, Checkbox, Dialog, Facts, Form, KeyFigure, KeyFigures, Loading, Notice, Stack, showDate, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { readSuppliers } from '../../inventory/screens/data.mjs';
import { SupplierDialog } from '../../inventory/screens/suppliers.mjs';
import { nameSupplier } from '../commands.mjs';
import { ListTable, php, plural } from './common.mjs';
import { SupplierPicker, useSuppliers } from './supplier.mjs';

const mayName = (bill) => bill.isCost && bill.paid === 0;
const AT_ONCE = 90;
const sameParty = (a, b) => a.party.trim().toLowerCase() === b.party.trim().toLowerCase();

/** Names who is owed for a cost of an earlier edition. `alike` are the other open ones with the same name in words. */
export function NameSupplier({ store, ctx, run, bill, alike = [], onClose }) {
  const suppliers = useSuppliers(store);
  const [fresh, setFresh] = useState(null);
  const known = (suppliers.value ?? []).find((row) => row.Name.trim().toLowerCase() === (bill.party ?? '').trim().toLowerCase());
  const form = useForm({
    initial: { supplier: '', all: true }, check: ({ supplier }) => ({ supplier: !(supplier || known) && 'Choose who is paid.' }),
    submit: async ({ supplier, all }) => {
      const costs = [bill, ...(all ? alike : [])].slice(0, AT_ONCE).map(({ id }) => id);
      await run(nameSupplier, { costs, supplier: supplier || known.id }, { saved: { title: costs.length > 1 ? `The supplier of ${plural(costs.length, 'cost')} is named` : 'The supplier is named', detail: 'It can now be paid from the page of the supplier.' } });
      onClose();
    },
  });
  const field = form.field('supplier');
  return html`<${Dialog} open title="Name the supplier" onClose=${onClose}><${Form} form=${form} submitLabel="Name the supplier" onCancel=${onClose}>
    <${Facts} items=${[['Cost', bill.what], ['Date', showDate(bill.date)], bill.party && ['Bought from', bill.party], ['Left to pay', php(bill.balance)]]} />
    <${SupplierPicker} label="Supplier" ...${{ suppliers }} date=${bill.date} onNew=${setFresh} ...${field} value=${field.value || known?.id || ''} />
    ${alike.length > 0 && html`<${Checkbox} label=${`Also for the other ${plural(alike.length, 'cost')} bought from ${bill.party}`} ...${form.field('all')} />`}
    <p class="hint">A supplier is named once. If it is the wrong one, take the cost back and post it again.</p>
  <//><//>
  ${fresh !== null && html`<${SupplierDialog} ...${{ store, ctx, run }} name=${fresh} onSaved=${(id) => { suppliers.reload(); form.set({ supplier: id }); }} onClose=${() => setFresh(null)} />`}`;
}

/** What is owed without a supplier: costs of an earlier edition, and what was written to accounts payable in the books by hand. */
export function UnnamedScreen({ store, ctx, run, navigate }) {
  const read = useLoad(async () => {
    const [{ unnamed }, projects] = await Promise.all([readSuppliers(store, ctx), store.list('project')]);
    const named = new Map(projects.map(({ id, data }) => [id, data.Name]));
    return { ...unnamed, bills: unnamed.bills.map((bill) => ({ ...bill, projectName: named.get(bill.project) ?? '' })) };
  }, [store, ctx.businessDate]);
  const [bill, setBill] = useState(null);
  const canName = store.can('create', 'costSupplier');
  const columns = [
    { key: 'what', title: 'What', wrap: true }, { key: 'party', title: 'Bought from', wrap: true }, { key: 'projectName', title: 'Project', wrap: true, value: (row) => row.projectName || (row.isByHand ? 'Written in the books' : '') },
    { key: 'date', title: 'Date', type: 'date' }, { key: 'balance', title: 'Left to pay', type: 'money', total: true },
    { key: 'name', title: 'Supplier', sort: false, value: () => '', render: (row) => canName && row.isCost && row.paid > 0 ? 'Partly paid with a voucher' : canName && row.isCost && html`<${Button} onClick=${(event) => { event.stopPropagation(); setBill(row); }}>Name it<span class="unseen"> for ${row.what}</span><//>` },
  ];
  return html`<${Screen} title="No supplier named" sub="What is owed, but does not say to whom" more=${html`<${Button} icon="left" onClick=${() => navigate('inventory-suppliers')}>All suppliers<//>`}>
    <${Loading} of=${read}>${({ value }) => html`<${Stack}>
      <${KeyFigures} label="No supplier named"><${KeyFigure} label=${value.owed < 0 ? 'Paid ahead' : 'We owe'} type="money" value=${Math.abs(value.owed)} /><//>
      <${Notice}>Costs on account that were posted before a supplier was asked for stand here. Name the supplier, then pay it from the page of the supplier. A voucher or an entry that you wrote in the books for accounts payable is counted here too, for the oldest first.<//>
      <${ListTable} file="no-supplier-named" caption="No supplier named" columns=${columns} rows=${value.bills} sort="date" onOpen=${(row) => (row.isCost ? navigate('construction-project', { id: row.project, tab: 'costs' }) : navigate('books-journal'))} empty=${{ title: 'Nothing is left here', body: 'Everything that is owed names its supplier.' }} />
    <//>`}<//>
    ${bill && html`<${NameSupplier} ...${{ store, ctx, run, bill }} alike=${bill.party ? read.value.bills.filter((row) => mayName(row) && row.id !== bill.id && sameParty(row, bill)) : []} onClose=${() => setBill(null)} />`}
  <//>`;
}
