// Customers who buy now and pay later: who owes what, and the account of one of them.
import { html, Button, Choice, Columns, DataTable, DateInput, DateRange, Dialog, Facts, Form, KeyFigure, KeyFigures, Loading, MoneyInput, Panel, Screen, SheetRows, Stack, TextInput, checkMoney, dec, money, monthStart, showDate, sum, useForm, useLoad, useState, useToast } from '../../../shell/kit.mjs';
import { listAll } from '../../inventory/commands/common.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { customerStatement, receivables } from '../reports.mjs';
import { ShiftNotice, above, customerName, flat, plural, useLists, useTill } from './common.mjs';
import { CollectDialog } from './collect.mjs';
import { NewCustomer } from './sell-customer.mjs';
import { isManager } from './approve.mjs';

const AGES = [['notDue', 'Not due yet'], ['days30', '1 to 30 late'], ['days60', '31 to 60'], ['days90', '61 to 90'], ['over90', 'Over 90']];
const NAMED = [{ key: 'name', title: 'Customer' }, { key: 'phone', title: 'Phone' }];
const AMOUNTS = [{ key: 'total', title: 'Owed', type: 'money', total: true }, ...AGES.map(([key, title]) => ({ key, title, type: 'money', total: true }))];
const LISTED = [NAMED[0], ...AMOUNTS, { key: 'creditLimit', title: 'Credit limit', type: 'money' }, NAMED[1]];

async function readAccounts(store, date, ctx) {
  const [owed, customers] = await Promise.all([receivables(store, { date }, ctx), listAll(store, 'customer')]);
  const byCustomer = new Map(owed.rows.map((row) => [row.customer, row]));
  const all = customers.filter((c) => c.state !== 'Merged').map((c) => ({ id: c.id, customer: c.id, phone: c.Phone ?? '', creditLimit: c.CreditLimit ?? null, total: 0, ...byCustomer.get(c.id), name: customerName(c) }));
  return { ...owed, all };
}

export function Accounts({ store, ctx, run, navigate }) {
  const [date, setDate] = useState(ctx.businessDate);
  const [who, setWho] = useState('owing');
  const [adding, setAdding] = useState(false);
  const [printing, setPrinting] = useState(false);
  const read = useLoad(() => (date ? readAccounts(store, date, ctx) : null), [store, date]);
  const value = read.value;
  const rows = value ? (who === 'owing' ? value.all.filter((r) => above(r.total)) : value.all) : [];
  const late = value ? dec(value.totals.total).sub(dec(value.totals.notDue)) : dec(0);
  return html`<${Screen} title="Customer accounts" wide more=${html`<${Button} icon="print" disabled=${!value} onClick=${() => setPrinting(true)}>Print what is owed<//><${Button} icon="plus" onClick=${() => setAdding(true)}>Add a customer<//>`}>
    <${Columns} min=${260}><${DateInput} label="Owed at the end of" value=${date} onValue=${setDate} max=${ctx.businessDate} />
      <${Choice} label="Show" value=${who} onValue=${setWho} options=${[{ value: 'owing', label: 'Those who owe' }, { value: 'all', label: 'All customers' }]} /><//>
    <${Loading} of=${read}>${() => value && html`<${Stack}>
      <${KeyFigures} label="What is owed"><${KeyFigure} label="Owed to the shop" type="money" value=${value.totals.total} note=${plural(value.rows.length, 'customer')} /><${KeyFigure} label="Late" type="money" value=${late} tone=${above(late) ? 'wait' : undefined} /><//>
      <${ListTable} key=${who} caption="Customer accounts" file=${`owed-${date}`} columns=${LISTED} rows=${rows} capped=${value.capped} sort=${who === 'owing' ? '-total' : 'name'} onOpen=${(r) => navigate('pos-account', { id: r.id })} empty=${{ title: 'Nobody owes anything', body: 'A sale paid on account shows here until it is paid.' }} />
    <//>`}<//>
    ${adding && html`<${NewCustomer} ctx=${ctx} run=${run} onClose=${() => setAdding(false)} onSaved=${(id) => navigate('pos-account', { id })} />`}
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="receivables" title="What customers owe" onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Owed at the end of', showDate(date)], ['Customers', String(value.rows.length)], ['Owed', money(value.totals.total, { currency: true }), 'strong']]} /><${PaperTable} columns=${[...NAMED, ...AMOUNTS]} rows=${value.rows} totals=${!value.capped} /><//>`}<//>`}
  <//>`;
}

const WHAT = { Sale: 'Bought on account', Payment: 'Payment, thank you', Return: 'Goods returned' };
const statementColumns = [
  { key: 'date', title: 'Date', type: 'date' }, { key: 'number', title: 'Number' }, { key: 'what', title: 'What', value: (r) => [WHAT[r.what] ?? r.what, r.reference].filter(Boolean).join(', ') },
  { key: 'charge', title: 'Charge', type: 'money', total: true, value: (r) => (above(r.amount) ? r.amount : '') }, { key: 'payment', title: 'Payment', type: 'money', total: true, value: (r) => (dec(r.amount).cmp(0) < 0 ? dec(r.amount).neg() : '') }, { key: 'balance', title: 'Balance', type: 'money' },
];

export function Account({ store, ctx, run, navigate, params }) {
  const till = useTill(store, ctx);
  const lists = useLists(store, ['payMethod']);
  const [range, setRange] = useState({ from: monthStart(ctx.businessDate), to: ctx.businessDate });
  const [open, setOpen] = useState('');
  const { id } = params;
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(async () => {
    const [entry, owed, statement] = await Promise.all([store.get(id), receivables(store, { customer: id, date: '9999-12-31' }, ctx), ready ? customerStatement(store, { customer: id, ...range }) : { opening: 0, rows: [], closing: 0 }]);
    return { customer: flat(entry), sales: owed.rows[0]?.sales ?? [], owed: sum((owed.rows[0]?.sales ?? []).map((s) => s.owed)), statement };
  }, [store, id, range.from, range.to]);
  const data = read.value;
  const name = customerName(data?.customer);
  const close = () => setOpen('');
  const late = (sale) => sale.due && sale.due < ctx.businessDate;
  const statementRows = data ? [{ id: 'before', date: range.from, number: '', what: 'Balance before', reference: '', amount: 0, balance: data.statement.opening }, ...data.statement.rows] : [];
  return html`<${Screen} title=${name || 'Account'} sub=${data?.customer.Phone} more=${data && html`<${Button} icon="print" onClick=${() => setOpen('print')}>Print the statement<//>${isManager(ctx) && html`<${Button} icon="edit" onClick=${() => setOpen('edit')}>Change details<//>`}<${Button} quiet onClick=${() => navigate('pos-accounts')}>All accounts<//>`}
    main=${data && above(data.owed) && till.holds && html`<${Button} main disabled=${!till.shift} onClick=${() => setOpen('collect')}>Collect a payment<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${above(data.owed) && html`<${ShiftNotice} ...${{ till, ctx, navigate }} what="Money can be collected only while your shift is open." />`}
      <${KeyFigures} label="This account"><${KeyFigure} label="Owed now" type="money" value=${data.owed} /><${KeyFigure} label="Credit limit" value=${data.customer.CreditLimit === undefined || data.customer.CreditLimit === null ? 'Not set' : money(data.customer.CreditLimit)} /><//>
      ${data.customer.Address && html`<${Facts} items=${[['Address', data.customer.Address]]} />`}
      ${data.sales.length > 0 && html`<${Panel} title="Sales not paid yet"><${DataTable} caption="Sales not paid yet" rows=${data.sales} onOpen=${(s) => navigate('pos-sale', { id: s.id })} rowTone=${(s) => (late(s) ? 'wait' : '')} columns=${[
        { key: 'number', title: 'Sale', value: (s) => s.number ?? 'Not sent yet' }, { key: 'date', title: 'Day', type: 'date' }, { key: 'due', title: 'To be paid by', type: 'date' }, { key: 'goods', title: 'Sale amount', type: 'money' }, { key: 'paid', title: 'Paid', type: 'money' }, { key: 'owed', title: 'Owed', type: 'money', total: true }]} /><//>`}
      <${Panel} title="Statement"><${DateRange} label="Days" value=${range} onValue=${setRange} />
        <${ListTable} caption="Statement" file=${`statement-${range.from}-to-${range.to}`} search=${false} columns=${statementColumns.map((c) => ({ ...c, sort: false }))} rows=${statementRows} phone="scroll" />
        <p><strong>Owed at the end: ${money(data.statement.closing, { currency: true })}</strong></p><//>
    <//>`}<//>
    ${open === 'collect' && html`<${CollectDialog} run=${run} me=${till.me} methods=${lists.value?.payMethod ?? []} customer=${id} name=${name} owed=${data.owed} onClose=${close} />`}
    ${open === 'edit' && html`<${EditCustomer} store=${store} customer=${data.customer} onClose=${close} onSaved=${read.reload} />`}
    ${open === 'print' && html`<${ReportPrint} store=${store} ctx=${ctx} name="statement" title="Statement of account" onClose=${close}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Customer', name], data.customer.Address && ['Address', data.customer.Address], ['Days', `${showDate(range.from)} to ${showDate(range.to)}`], ['Balance before', money(data.statement.opening)]]} />
      <${PaperTable} columns=${statementColumns} rows=${data.statement.rows} /><${SheetRows} rows=${[['Amount owed', money(data.statement.closing, { currency: true }), 'strong']]} /><//>`}<//>`}
  <//>`;
}

function EditCustomer({ store, customer, onSaved, onClose }) {
  const toast = useToast();
  const FIELDS = ['FirstName', 'LastName', 'Company', 'Phone', 'Address', 'CreditLimit'];
  const form = useForm({
    initial: Object.fromEntries(FIELDS.map((f) => [f, String(customer[f] ?? '')])),
    check: (v) => ({ CreditLimit: checkMoney(v.CreditLimit, { min: 0 }) }),
    submit: async (v) => {
      const now = await store.get(customer.id);
      const changed = Object.fromEntries(FIELDS.map((f) => [f, v[f].trim() === '' ? undefined : f === 'CreditLimit' ? dec(v[f]).toNumber() : v[f].trim()]));
      await store.update(customer.id, { ...now.data, ...changed }, { version: now.version });
      toast.good({ title: `${customerName(changed)} is changed` });
      onSaved();
      onClose();
    },
  });
  return html`<${Dialog} open title="Change details" onClose=${onClose}><${Form} form=${form} submitLabel="Save the changes" onCancel=${onClose}><${Stack}>
    <${Columns} min=${200}><${TextInput} label="First name" ...${form.field('FirstName')} /><${TextInput} label="Last name" required ...${form.field('LastName')} /><${TextInput} label="Business name" ...${form.field('Company')} /><${TextInput} label="Phone" type="tel" ...${form.field('Phone')} /><//>
    <${TextInput} label="Address" ...${form.field('Address')} /><${MoneyInput} label="Credit limit" min="0" hint="Up to this amount a cashier may sell on account. Without a limit each time needs an approval." ...${form.field('CreditLimit')} />
  <//><//><//>`;
}
