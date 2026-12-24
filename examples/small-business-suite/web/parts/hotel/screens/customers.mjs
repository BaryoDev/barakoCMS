import { html, Columns, Notice, TextInput, DateInput, MoneyInput, checkMoney, dec, sum, useLoad } from '../../../shell/kit.mjs';
import { customerAccounts } from '../reports.mjs';
import { CUSTOMER_FIELDS } from '../commands/customers.mjs';
import { guestName } from './common.mjs';
import { CustomerView } from './customer-view.mjs';
import { SetupList } from './setup-list.mjs';

const text = (label, name, more = {}) => (form) => html`<${TextInput} label=${label} ...${more} ...${form.field(name)} />`;
const BOXES = [
  text('First name', 'FirstName'), text('Last name', 'LastName', { required: true }), text('Company', 'Company'), text('Phone', 'Phone', { type: 'tel' }), text('Email', 'Email', { type: 'email' }), text('Nationality', 'Nationality'),
  (form) => html`<${DateInput} label="Birth date" ...${form.field('BirthDate')} />`, text('Kind of ID', 'IdKind', { placeholder: "Passport, driver's licence" }), text('ID number', 'IdNumber'),
  (form) => html`<${MoneyInput} label="Credit limit" min="0" hint="Leave empty for no limit." ...${form.field('CreditLimit')} />`,
];
const same = (a, b) => guestName(a).trim().toLowerCase() === guestName(b).trim().toLowerCase() && guestName(a).trim() !== '';

/** Guests and customers are one list, whoever sells to them. */
export function Customers({ store, ctx, run, navigate }) {
  const owing = useLoad(async () => (store.definition('booking') ? (await customerAccounts(store, {}, ctx)).rows : []), [store]);
  const owed = new Map((owing.value ?? []).map((r) => [r.customer, sum(r.stays.map((s) => s.owed))]));
  return html`<${SetupList} ...${{ store, ctx }} type="customer" query=${{ state: 'Active' }} title="Customers" one="customer" size="large" intro="Everybody who stayed, bought something or has an account." sort="name"
    columns=${() => [
      { key: 'name', title: 'Name', value: (c) => guestName(c) }, { key: 'Company', title: 'Company' }, { key: 'Phone', title: 'Phone' }, { key: 'Address', title: 'Address', wrap: true }, { key: 'IdNumber', title: 'ID number' },
      { key: 'owed', title: 'Owes', type: 'money', value: (c) => (owed.has(c.id) ? owed.get(c.id) : ''), total: true }]}
    toForm=${(c) => Object.fromEntries(CUSTOMER_FIELDS.map((name) => [name, c?.[name] === undefined || c[name] === null ? '' : name === 'CreditLimit' ? dec(c[name]).toFixed(2) : String(c[name])]))}
    toData=${(v) => Object.fromEntries(CUSTOMER_FIELDS.map((name) => [name, name === 'CreditLimit' && v[name] ? dec(v[name]).toNumber() : v[name].trim()]))}
    check=${(v) => ({ LastName: v.LastName.trim() ? '' : 'Type at least the last name.', CreditLimit: checkMoney(v.CreditLimit, { min: 0 }) })}
    fields=${(form, lists, entry, all) => {
      const twin = all.find((c) => c.id !== entry?.id && same(c, form.values));
      return html`<${Columns} min=${230}>${BOXES.map((box) => box(form))}<//><${TextInput} label="Address" multiline ...${form.field('Address')} /><${TextInput} label="Notes" multiline ...${form.field('Notes')} />
        ${twin && html`<${Notice} tone="wait" title=${`${guestName(twin)} is already on the list`}>${[twin.Phone, twin.Address].filter(Boolean).join(', ') || 'No phone number is written there.'} Save only if this is another person.<//>`}`;
    }}
    view=${(p) => html`<${CustomerView} key=${p.row.id} ...${{ store, ctx, run, navigate }} ...${p} owes=${owed.get(p.row.id)} onChanged=${() => { p.reload(); owing.reload(); }} />`} />`;
}
