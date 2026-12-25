import { html, Columns, Notice, TextInput, DateInput, MoneyInput, QuantityInput, checkMoney, dec, useCallback, useLoad } from '../../../shell/kit.mjs';
import { CUSTOMER_FIELDS } from '../commands/customers.mjs';
import { NEWEST, findCustomers, useFound } from '../../shared/find-customers.mjs';
import { mayApprove } from '../../shared/approval-dialog.mjs';
import { owedAccounts, usesPart } from '../../shared/owed.mjs';
import { flat, guestName } from './common.mjs';
import { CustomerView, NotAll } from './customer-view.mjs';
import { limitNote } from './notes.mjs';
import { SetupList } from './setup-list.mjs';

const text = (label, name, more = {}) => (form) => html`<${TextInput} label=${label} ...${more} ...${form.field(name)} />`;
const NAME = [text('First name', 'FirstName'), text('Last name', 'LastName', { required: true })];
const BOXES = [
  text('Company', 'Company'), text('Phone', 'Phone', { type: 'tel' }), text('Email', 'Email', { type: 'email' }), text('Nationality', 'Nationality'),
  (form) => html`<${DateInput} label="Birth date" ...${form.field('BirthDate')} />`, text('Kind of ID', 'IdKind', { placeholder: "Passport, driver's licence" }), text('ID number', 'IdNumber'),
  (form, ctx) => html`<${MoneyInput} label="Credit limit" min="0" disabled=${!mayApprove(ctx.user)} hint=${mayApprove(ctx.user) ? 'Up to this amount a cashier may sell on account. Without a limit each time needs an approval.' : 'Only the owner or a supervisor changes this.'} ...${form.field('CreditLimit')} />`,
  (form) => html`<${QuantityInput} label="Days to pay" unit="days" places=${0} min="0" hint="After leaving on account. Empty: the usual days." ...${form.field(DAYS)} />`,
];
const DAYS = 'DaysToPay';
const FIELDS = [...CUSTOMER_FIELDS, DAYS];
const toBox = (name, value) => (value === undefined || value === null ? '' : name === 'CreditLimit' ? dec(value).toFixed(2) : String(value));
const toStore = (name, typed) => (typed.trim() === '' ? '' : name === 'CreditLimit' ? dec(typed).toNumber() : name === DAYS ? Number(typed) : typed.trim());
const wrongDays = (typed) => (/^\d{0,3}$/.test(typed.trim()) ? '' : 'Type whole days, up to 999.');
const same = (a, b) => guestName(a).trim().toLowerCase() === guestName(b).trim().toLowerCase() && guestName(a).trim() !== '';

/** Says that somebody of this name is on the list already, also when the entry is too old to be among those read. */
function Twin({ all, id, values, older }) {
  const { found } = useFound(older, guestName(values).trim());
  const twin = [...all, ...(found ?? []).map(flat)].find((c) => c.id !== id && same(c, values));
  return twin && html`<${Notice} tone="wait" live title=${`${guestName(twin)} is already on the list`}>${[twin.Phone, twin.Address].filter(Boolean).join(', ') || 'No phone number is written there'}. Save only if this is another person.<//>`;
}

const DID = [['hotel', 'stayed'], ['pos', 'bought something'], ['construction', 'had a project']];

/** Guests and customers are one list, whoever sells to them. */
export function Customers({ store, ctx, run, navigate }) {
  const owing = useLoad(() => owedAccounts(store, { date: ctx.businessDate }, ctx), [store, ctx.businessDate]);
  const owed = new Map((owing.value?.rows ?? []).map((r) => [r.id, r.owed]));
  const older = useCallback((words) => findCustomers(store, words), [store]);
  const did = DID.filter(([part]) => usesPart(store, ctx, part)).map(([, words]) => words);
  return html`<${SetupList} ...${{ store, ctx }} type="customer" query=${{ state: 'Active', limit: NEWEST }} older=${older} title="Customers" one="customer" size="large" intro=${`Everybody who ${[...did, 'has an account'].join(', ').replace(/, ([^,]*)$/, ' or $1')}.`} note=${() => html`<${NotAll} hidden=${owing.value?.hidden} />`} sort="name"
    columns=${() => [
      { key: 'name', title: 'Name', value: (c) => guestName(c) }, { key: 'Company', title: 'Company' }, { key: 'Phone', title: 'Phone' }, { key: 'Address', title: 'Address', wrap: true }, ...(usesPart(store, ctx, 'hotel') ? [{ key: 'IdNumber', title: 'ID number' }] : []),
      { key: 'CreditLimit', title: 'Credit limit', type: 'money' }, { key: 'owed', title: 'Owes', type: 'money', value: (c) => owed.get(c.id) || '', total: true }]}
    toForm=${(c) => Object.fromEntries(FIELDS.map((name) => [name, toBox(name, c?.[name])]))}
    toData=${(v) => Object.fromEntries(FIELDS.map((name) => [name, toStore(name, v[name])]))}
    check=${(v) => ({ LastName: v.LastName.trim() ? '' : 'Type at least the last name.', CreditLimit: checkMoney(v.CreditLimit, { min: 0 }), DaysToPay: wrongDays(v.DaysToPay) })}
    fields=${(form, lists, entry, all, isPart) => {
      return html`<${Columns} min=${230}>${NAME.map((box) => box(form))}<//>
        <${Twin} all=${all} id=${entry?.id} values=${form.values} older=${isPart ? older : null} />
        <${Columns} min=${230}>${BOXES.map((box) => box(form, ctx))}<//><${TextInput} label="Address" multiline ...${form.field('Address')} /><${TextInput} label="Notes" multiline ...${form.field('Notes')} />`;
    }}
    saved=${({ entry, data }) => limitNote(store, ctx, { subject: guestName(data), id: entry?.id, from: entry?.data.CreditLimit, to: data.CreditLimit })}
    view=${(p) => html`<${CustomerView} key=${p.row.id} ...${{ store, ctx, run, navigate }} ...${p} owes=${owed.get(p.row.id)} onChanged=${() => { p.reload(); owing.reload(); }} />`} />`;
}
