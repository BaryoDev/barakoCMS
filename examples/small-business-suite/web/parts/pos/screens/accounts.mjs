// Customers who buy now and pay later: who owes what, and the account of one of them.
import { html, Button, Choice, Columns, DataTable, DateInput, DateRange, Dialog, Facts, Form, KeyFigure, KeyFigures, Loading, MoneyInput, Panel, Screen, SheetRows, Stack, TextInput, checkMoney, dec, money, monthStart, showDate, sum, useForm, useKept, useLoad, useState, useToast } from '../../../shell/kit.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { ReportPrint } from '../../hotel/screens/report-kit.mjs';
import { receivables } from '../reports.mjs';
import { NotAll } from '../../hotel/screens/customer-view.mjs';
import { limitNote } from '../../hotel/screens/notes.mjs';
import { customerNames } from '../../shared/customer-names.mjs';
import { accountStatement, owedAccount, owedAccounts } from '../../shared/owed.mjs';
import { useKeeping } from '../../shared/keep-balances.mjs';
import { owedColumns, owedPaper } from '../../shared/owed-columns.mjs';
import { ShiftNotice, above, flat, plural, useLists, useTill } from './common.mjs';
import { CollectDialog } from './collect.mjs';
import { NewCustomer } from './sell-customer.mjs';
import { isManager } from './approve.mjs';

const LAST_DAY = '9999-12-31';

export function Accounts({ store, ctx, run, navigate }) {
  const [date, setDate] = useKept('date', ctx.businessDate);
  const [who, setWho] = useKept('who', 'owing');
  const [adding, setAdding] = useState(false);
  const [printing, setPrinting] = useState(false);
  const read = useLoad(() => (date ? owedAccounts(store, { date, all: who === 'all' }, ctx) : null), [store, date, who === 'all']);
  const value = read.value;
  useKeeping(store, ctx, value);
  const owing = value ? value.rows.filter((r) => !dec(r.owed).isZero()) : [];
  const rows = value && who === 'all' ? value.rows : owing;
  return html`<${Screen} title="Customer accounts" wide more=${html`<${Button} icon="print" disabled=${!value} onClick=${() => setPrinting(true)}>Print what is owed<//><${Button} icon="plus" onClick=${() => setAdding(true)}>Add a customer<//>`}>
    <${Columns} min=${260}><${DateInput} label="Owed at the end of" value=${date} onValue=${setDate} max=${ctx.businessDate} />
      <${Choice} label="Show" value=${who} onValue=${setWho} options=${[{ value: 'owing', label: 'Those who owe' }, { value: 'all', label: 'All customers' }]} /><//>
    <${Loading} of=${read}>${() => value && html`<${Stack}>
      <${NotAll} hidden=${value.hidden} />
      <${KeyFigures} label="What is owed"><${KeyFigure} label="Owed to the shop" type="money" value=${value.totals.owed} note=${plural(owing.length, 'customer')} /><${KeyFigure} label="Late" type="money" value=${value.totals.late} tone=${above(value.totals.late) ? 'wait' : undefined} /><//>
      <${ListTable} key=${who} caption="Customer accounts" file=${`owed-${date}`} columns=${owedColumns(value.totals)} rows=${rows} sort=${who === 'owing' ? '-owed' : 'name'} onOpen=${(r) => navigate('pos-account', { id: r.id })} empty=${{ title: 'Nobody owes anything', body: 'A sale paid on account shows here until it is paid.' }} />
    <//>`}<//>
    ${adding && html`<${NewCustomer} ctx=${ctx} run=${run} onClose=${() => setAdding(false)} onSaved=${(id) => navigate('pos-account', { id })} />`}
    ${printing && html`<${ReportPrint} store=${store} ctx=${ctx} name="receivables" title="What customers owe" onClose=${() => setPrinting(false)}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Owed at the end of', showDate(date)], ['Customers', String(owing.length)], ['Owed', money(value.totals.owed, { currency: true }), 'strong']]} /><${PaperTable} columns=${owedPaper()} rows=${owing} /><//>`}<//>`}
  <//>`;
}

const statementColumns = [
  { key: 'date', title: 'Date', type: 'date' }, { key: 'number', title: 'Number' }, { key: 'what', title: 'What', wrap: true, value: (r) => [r.what, r.detail].filter(Boolean).join(', ') },
  { key: 'charge', title: 'Charge', type: 'money', total: true, value: (r) => r.charge ?? '' }, { key: 'payment', title: 'Payment', type: 'money', total: true, value: (r) => r.payment ?? '' }, { key: 'balance', title: 'Balance', type: 'money' },
];

export function Account({ store, ctx, run, navigate, params }) {
  const till = useTill(store, ctx);
  const lists = useLists(store, ['payMethod']);
  const [range, setRange] = useKept('range', { from: monthStart(ctx.businessDate), to: ctx.businessDate });
  const [open, setOpen] = useState('');
  const { id } = params;
  const ready = range.from && range.to && range.from <= range.to;
  const read = useLoad(async () => {
    const [entry, till, all, statement] = await Promise.all([
      store.get(id), receivables(store, { customer: id, date: LAST_DAY }, ctx), owedAccount(store, { id, date: LAST_DAY }, ctx), ready ? accountStatement(store, { id, ...range }, ctx) : { opening: 0, rows: [], closing: 0 },
    ]);
    const sales = till.rows[0]?.sales ?? [];
    return { customer: flat(entry), sales, atTill: sum(sales.map((s) => s.owed)), owed: all.account?.owed ?? 0, left: all.account?.left ?? null, hidden: all.hidden, statement };
  }, [store, id, range.from, range.to]);
  const data = read.value;
  const name = customerNames(data?.customer);
  const close = () => setOpen('');
  const late = (sale) => sale.due && sale.due < ctx.businessDate;
  const statementRows = data ? [{ id: 'before', date: range.from, number: '', what: 'Balance before', balance: data.statement.opening }, ...data.statement.rows] : [];
  return html`<${Screen} title=${name || 'Account'} sub=${data?.customer.Phone} more=${data && html`<${Button} icon="print" onClick=${() => setOpen('print')}>Print the statement<//>${isManager(ctx) && html`<${Button} icon="edit" onClick=${() => setOpen('edit')}>Change details<//>`}<${Button} quiet onClick=${() => navigate('pos-accounts')}>All accounts<//>`}
    main=${data && above(data.atTill) && till.holds && html`<${Button} main disabled=${!till.shift} onClick=${() => setOpen('collect')}>Collect a payment<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      <${NotAll} hidden=${data.hidden} />
      ${above(data.atTill) && html`<${ShiftNotice} ...${{ till, ctx, navigate }} what="Money can be collected only while your shift is open." />`}
      <${KeyFigures} label="This account"><${KeyFigure} label="Owed now" type="money" value=${data.owed} note=${dec(data.owed).eq(data.atTill) ? '' : `Of that at the till ${money(data.atTill)}`} /><${KeyFigure} label="Credit limit" note=${data.left === null ? '' : above(data.left) ? `${money(data.left)} left` : 'Nothing left'} value=${data.customer.CreditLimit === undefined || data.customer.CreditLimit === null ? 'Not set' : money(data.customer.CreditLimit)} /><//>
      ${data.customer.Address && html`<${Facts} items=${[['Address', data.customer.Address]]} />`}
      ${data.sales.length > 0 && html`<${Panel} title="Sales not paid yet"><${DataTable} caption="Sales not paid yet" rows=${data.sales} onOpen=${(s) => navigate('pos-sale', { id: s.id })} rowTone=${(s) => (late(s) ? 'wait' : '')} columns=${[
        { key: 'number', title: 'Sale', value: (s) => s.number ?? 'Not sent yet' }, { key: 'date', title: 'Day', type: 'date' }, { key: 'due', title: 'To be paid by', type: 'date' }, { key: 'goods', title: 'Sale amount', type: 'money' }, { key: 'paid', title: 'Paid', type: 'money' }, { key: 'owed', title: 'Owed', type: 'money', total: true }]} /><//>`}
      <${Panel} title="Statement"><${DateRange} label="Days" value=${range} onValue=${setRange} />
        <${ListTable} caption="Statement" file=${`statement-${range.from}-to-${range.to}`} search=${false} columns=${statementColumns.map((c) => ({ ...c, sort: false }))} rows=${statementRows} phone="scroll" />
        <p><strong>Owed at the end: ${money(data.statement.closing, { currency: true })}</strong></p><//>
    <//>`}<//>
    ${open === 'collect' && html`<${CollectDialog} store=${store} ctx=${ctx} run=${run} me=${till.me} methods=${lists.value?.payMethod ?? []} customer=${id} name=${name} owed=${data.atTill} onClose=${close} />`}
    ${open === 'edit' && html`<${EditCustomer} store=${store} ctx=${ctx} customer=${data.customer} onClose=${close} onSaved=${read.reload} />`}
    ${open === 'print' && html`<${ReportPrint} store=${store} ctx=${ctx} name="statement" title="Statement of account" onClose=${close}>${() => html`<${Stack}>
      <${SheetRows} rows=${[['Customer', name], data.customer.Address && ['Address', data.customer.Address], ['Days', `${showDate(range.from)} to ${showDate(range.to)}`], ['Balance before', money(data.statement.opening)]]} />
      <${PaperTable} columns=${statementColumns} rows=${data.statement.rows} /><${SheetRows} rows=${[['Amount owed', money(data.statement.closing, { currency: true }), 'strong']]} /><//>`}<//>`}
  <//>`;
}

function EditCustomer({ store, ctx, customer, onSaved, onClose }) {
  const toast = useToast();
  const FIELDS = ['FirstName', 'LastName', 'Company', 'Phone', 'Address', 'CreditLimit'];
  const form = useForm({
    initial: Object.fromEntries(FIELDS.map((f) => [f, String(customer[f] ?? '')])),
    check: (v) => ({ CreditLimit: checkMoney(v.CreditLimit, { min: 0 }) }),
    submit: async (v) => {
      const now = await store.get(customer.id);
      const changed = Object.fromEntries(FIELDS.map((f) => [f, v[f].trim() === '' ? undefined : f === 'CreditLimit' ? dec(v[f]).toNumber() : v[f].trim()]));
      await store.update(customer.id, { ...now.data, ...changed }, { version: now.version });
      await limitNote(store, ctx, { subject: customerNames(changed), id: customer.id, from: now.data.CreditLimit, to: changed.CreditLimit });
      toast.good({ title: `${customerNames(changed)} is changed` });
      onSaved();
      onClose();
    },
  });
  return html`<${Dialog} open title="Change details" onClose=${onClose}><${Form} form=${form} submitLabel="Save the changes" onCancel=${onClose}><${Stack}>
    <${Columns} min=${200}><${TextInput} label="First name" ...${form.field('FirstName')} /><${TextInput} label="Last name" required ...${form.field('LastName')} /><${TextInput} label="Business name" ...${form.field('Company')} /><${TextInput} label="Phone" type="tel" ...${form.field('Phone')} /><//>
    <${TextInput} label="Address" ...${form.field('Address')} /><${MoneyInput} label="Credit limit" min="0" hint="Up to this amount a cashier may sell on account. Without a limit each time needs an approval." ...${form.field('CreditLimit')} />
  <//><//><//>`;
}
