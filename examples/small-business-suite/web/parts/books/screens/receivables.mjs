import {
  html, Screen, Button, Checkbox, Choice, Columns, DataTable, DateInput, DateRange, Dialog, Empty, Form, KeyFigure, KeyFigures, Loading, MoneyInput, Notice, Panel, SheetRows, SheetTable, Stack, TextInput,
  useForm, useLoad, useKept, useRef, useState, checkMoney, dec, isDay, money, showDate, today,
} from '../../../shell/kit.mjs';
import { countOf } from '../../../engine/whole.mjs';
import { PaperTable } from '../../hotel/screens/paper-table.mjs';
import { newPayment, savedSoFar, takeAll } from '../../shared/in-parts.mjs';
import { useKeeping } from '../../shared/keep-balances.mjs';
import { owedColumns, owedPaper } from '../../shared/owed-columns.mjs';
import { plural, typed } from './common.mjs';
import { DrawerChoice, DrawerNeeded, useShift } from './drawer.mjs';
import { accountStatement, collectOwed, owedAccount, owedAccounts, partsOf, payable, shareOut } from './owed.mjs';
import { ListTable, Paper as PrintSheet, rangeText } from './report.mjs';

const php = (value) => money(value, { currency: true });
const SHOWN = { owing: 'Those who owe', late: 'Late only', all: 'Every customer' };
const ELSEWHERE = { owing: 'They may owe nothing. Choose Every customer to look for them there.', late: 'They may not be late. Choose Every customer to look for them there.' };
const FITS = { owing: (row) => !dec(row.owed).isZero(), late: (row) => dec(row.late).cmp(dec(0)) > 0, all: () => true };

const NotSeen = ({ hidden }) => hidden.length > 0 && html`<${Notice} tone="wait" title="Not everything is in here">You may not see what is owed for: ${hidden.join(', ')}. Ask the owner.<//>`;

export function ReceivablesScreen({ store, ctx, navigate }) {
  const [date, setDate] = useKept('date', ctx.businessDate);
  const [show, setShow] = useKept('show', 'owing');
  const [printing, setPrinting] = useState(false);
  const read = useLoad(async () => {
    if (!isDay(date)) return null;
    const [owed, everybody] = await Promise.all([owedAccounts(store, { date, all: show === 'all' }, ctx), countOf(store, 'customer')]);
    return { ...owed, everybody };
  }, [store, date, show === 'all']);
  const { value } = read;
  useKeeping(store, ctx, value);
  const rows = value ? value.rows.filter(FITS[show]) : [];
  const owing = value ? value.rows.filter(FITS.owing).length : 0;
  const none = { owing: { title: 'Nobody owes anything', body: 'A stay, a sale or work that is billed and paid later shows here until it is paid.' }, late: { title: 'Nobody is late', body: 'What is owed is not due yet.' }, all: { title: 'No customers yet', body: 'They are added when somebody books, buys on account or gets a quotation.' } }[show];
  return html`<${Screen} title="Owed by customers" wide sub="What customers still owe the business, and for how long." more=${html`<${Button} icon="print" disabled=${!value} onClick=${() => setPrinting(true)}>Print<//>`}>
    <${Columns} min=${280}><${DateInput} label="Owed at the end of" buttons value=${date} max=${ctx.businessDate} onValue=${setDate} />
      <${Choice} label="Show" value=${show} onValue=${setShow} options=${Object.entries(SHOWN).map(([id, label]) => ({ value: id, label }))} /><//>
    <${Loading} of=${read}>${() => value && html`<${Stack}><${NotSeen} hidden=${value.hidden} />
      <${KeyFigures} label="What is owed"><${KeyFigure} label="Owed to the business" type="money" value=${value.totals.owed} note=${plural(owing, 'customer')} /><${KeyFigure} label="Of that, late" type="money" value=${value.totals.late} tone=${dec(value.totals.late).isZero() ? undefined : 'wait'} /><//>
      <${ListTable} key=${show} caption="Owed by customers" file=${`owed-by-customers-${date}`} columns=${owedColumns(show === 'late' ? null : value.totals)} rows=${rows} outOf=${value.everybody} elsewhere=${ELSEWHERE[show]} sort=${show === 'all' ? 'name' : '-owed'} onOpen=${(row) => navigate('books-receivable', { id: row.id })} empty=${none} />
    <//>`}<//>
    ${printing && value && html`<${PrintSheet} name="receivables" ...${{ store, ctx }} title="Owed by customers" onClose=${() => setPrinting(false)}>
      <${SheetRows} rows=${[['Owed at the end of', showDate(date)], ['Shown', SHOWN[show]], ['Customers', String(rows.length)]]} /><${NotSeen} hidden=${value.hidden} />
      <${PaperTable} columns=${owedPaper()} rows=${rows} />
    <//>`}
  <//>`;
}

const METHODS = { Cash: 'Cash', Cheque: 'Cheque', BankTransfer: 'Bank transfer', EWallet: 'E-wallet', Card: 'Card' };
/** The ways money is received: the ones of the till, or the plain ones where no drawer is used. */
async function methodsOf(store, drawer) {
  if (!drawer) return Object.entries(METHODS).map(([id, name]) => ({ id, name, kind: id }));
  const rows = (await store.list('payMethod')).map(({ id, data }) => ({ id, name: data.Name, kind: data.Kind, sort: data.Sort ?? 0, off: data.Inactive, needsReference: data.NeedsReference }));
  return rows.filter((one) => !one.off && METHODS[one.kind]).sort((a, b) => a.sort - b.sort);
}

const checkPayment = (methods, owed) => (values) => {
  const method = methods.find(({ id }) => id === values.method);
  const amount = checkMoney(values.amount, { required: true, min: '0.01' });
  return {
    amount: amount || (typed(values.amount).cmp(owed(values)) > 0 && `Only ${money(owed(values))} is owed on what you chose.`),
    tendered: method?.kind === 'Cash' && values.tendered && (checkMoney(values.tendered) || (typed(values.tendered).cmp(typed(values.amount)) < 0 && 'This is less than the amount to pay. Lower the amount for a part payment.')),
    reference: method?.needsReference && !values.reference.trim() && 'Write the reference number.',
    chequeNumber: method?.kind === 'Cheque' && !values.chequeNumber.trim() && 'Write the cheque number.',
  };
};

function MethodFields({ form, method, drawer }) {
  if (method?.kind === 'Cash') return drawer ? html`<${MoneyInput} label="Cash received" hint="Fill this in to see the change." ...${form.field('tendered')} />` : null;
  if (method?.kind === 'Cheque') return html`<${Columns} min=${170}><${TextInput} label="Bank" ...${form.field('bank')} /><${TextInput} label="Cheque number" required ...${form.field('chequeNumber')} /><//>`;
  return html`<${TextInput} label=${method?.kind === 'Card' ? 'Approval code on the slip' : 'Reference number'} required=${Boolean(method?.needsReference)} ...${form.field('reference')} />`;
}

/** What the payment goes to, oldest first. Taking a tick away sends the money to the others. */
function Shares({ items, form }) {
  const { shares } = shareOut(items.filter(({ key }) => !form.values.without.includes(key)), typed(form.values.amount));
  const paid = new Map(shares.map(({ item, amount }) => [item.key, amount]));
  const flip = (key) => (on) => form.set({ without: on ? form.values.without.filter((one) => one !== key) : [...form.values.without, key] });
  return html`<fieldset style=${{ border: 0, padding: 0, margin: 0 }}><legend>What it pays, the oldest first</legend>${items.map((item) => html`<div key=${item.key} style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: '16px', borderTop: '1px solid var(--line)', padding: '6px 0' }}>
    <${Checkbox} label=${`${item.number} ${item.what}`} hint=${`${php(item.owed)} owed${item.due ? `, due ${showDate(item.due)}` : ''}`} value=${!form.values.without.includes(item.key)} onValue=${flip(item.key)} />
    <strong style=${{ whiteSpace: 'nowrap' }}>${money(paid.get(item.key) ?? 0)}</strong></div>`)}</fieldset>`;
}

function CollectDialog({ run, account, methods, drawer, onClose }) {
  const items = payable(account);
  const so = useRef(newPayment()).current;
  const owedOn = ({ without }) => items.filter(({ key }) => !without.includes(key)).reduce((sum, item) => sum.add(item.owed), dec(0));
  const form = useForm({
    draft: `books-collect-${account.id}`,
    initial: { method: methods.find((one) => one.kind === 'Cash')?.id ?? methods[0]?.id ?? '', amount: owedOn({ without: [] }).toFixed(2), tendered: '', reference: '', bank: '', chequeNumber: '', note: '', without: [] }, check: checkPayment(methods, owedOn),
    submit: async ({ without, ...values }) => {
      const cash = methods.find(({ id }) => id === values.method).kind === 'Cash';
      const input = { customer: account.id, method: values.method, amount: values.amount, note: values.note.trim(), only: items.map(({ key }) => key).filter((key) => !without.includes(key)), ...(cash ? { tendered: values.tendered || undefined } : { reference: values.reference.trim(), bank: values.bank.trim(), chequeNumber: values.chequeNumber.trim() }) };
      await takeAll(run, collectOwed, input, { so, onPart: form.set, saved: ({ result }) => ({ title: `${php(result.amount)} received from ${account.name}`, detail: [result.change > 0 && `Give ${php(result.change)} change.`, result.left > 0 ? `${php(result.left)} is still owed.` : 'Nothing is owed any more.', 'A mistake is taken back from the record it was paid on.'].filter(Boolean).join(' ') }) });
      // The draft holds what was still to be taken before the last save.
      form.reset();
      onClose();
    },
  });
  const { values } = form;
  const partly = !form.busy && savedSoFar(so, php);
  const method = methods.find(({ id }) => id === values.method);
  const change = method?.kind === 'Cash' && values.tendered ? typed(values.tendered).sub(typed(values.amount)) : null;
  return html`<${Dialog} open title=${`Payment from ${account.name}`} onClose=${onClose}><${Form} form=${form} submitLabel=${`Save the payment of ${php(typed(values.amount))}`} onCancel=${onClose}><${Stack}>
    ${partly && html`<${Notice} tone="wait" live title=${partly.title}>${partly.body}<//>`}
    <${MoneyInput} label="Amount to pay" hint="Less than what is owed is a part payment." big required ...${form.field('amount')} />
    ${items.length > 1 ? html`<${Shares} ...${{ items, form }} />` : html`<p>For ${items[0].number} ${items[0].what}, ${php(items[0].owed)} owed.</p>`}
    <${Choice} label="Paid by" required options=${methods.map(({ id, name }) => ({ value: id, label: name }))} ...${form.field('method')} />
    <${MethodFields} ...${{ form, method, drawer }} />
    ${drawer && html`<${DrawerChoice} drawer=${drawer} />`}
    ${change && change.cmp(dec(0)) >= 0 && html`<p role="status" style=${{ fontSize: '1.5rem', fontWeight: 650 }}>Change ${php(change)}</p>`}
    <${TextInput} label="Note" ...${form.field('note')} />
  <//><//><//>`;
}

const itemColumns = [
  { key: 'number', title: 'Number' }, { key: 'what', title: 'For', wrap: true, value: (row) => [row.what, showDate(row.date, 'plain')].filter(Boolean).join(', ') }, { key: 'due', title: 'Due', type: 'date' },
  { key: 'charged', title: 'Charged', type: 'money', total: true }, { key: 'paid', title: 'Paid', type: 'money', total: true }, { key: 'owed', title: 'Owed', type: 'money', total: true },
];
const statementColumns = [
  { key: 'date', title: 'Date', type: 'date' }, { key: 'number', title: 'Number' }, { key: 'what', title: 'What', wrap: true, value: (row) => [row.what, row.detail].filter(Boolean).join(', ') },
  { key: 'charge', title: 'Charge', type: 'money', total: true }, { key: 'payment', title: 'Payment', type: 'money', total: true }, { key: 'balance', title: 'Balance', type: 'money' },
].map((column) => ({ ...column, sort: false }));

function StatementPaper({ store, ctx, account, range, statement, onClose }) {
  return html`<${PrintSheet} name="statement" ...${{ store, ctx, onClose }} title="Statement of account">
    <${SheetRows} rows=${[['Customer', account.name, 'strong'], account.address && ['Address', account.address], ['Dates', rangeText(range)], ['Balance before', money(statement.opening)]].filter(Boolean)} />
    <${SheetTable} columns=${statementColumns} rows=${statement.rows} />
    <${SheetRows} rows=${[[`Amount owed on ${showDate(range.to)}`, php(statement.closing), 'strong']]} />
  <//>`;
}

function Statement({ store, ctx, account, navigate, printing, onClose }) {
  const [range, setRange] = useKept('range', { from: `${ctx.businessDate.slice(0, 4)}-01-01`, to: ctx.businessDate });
  const ready = isDay(range.from) && isDay(range.to) && range.from <= range.to;
  const read = useLoad(() => (ready ? accountStatement(store, { id: account.id, ...range }, ctx) : null), [store, account.id, range.from, range.to]);
  const { value } = read;
  // A payment at the till knows its sale only by the payment itself.
  const open = async (row) => navigate(...(row.go ?? ['pos-sale', { id: (await store.get(row.id)).data.Sale }]));
  return html`<${Panel} title="Statement"><${Stack}>
    <${DateRange} label="Dates" value=${range} onValue=${setRange} />
    <${Loading} of=${read}>${() => value && html`<${Stack}>
      <p>Balance before ${showDate(range.from)}: <strong>${php(value.opening)}</strong></p>
      <${ListTable} caption="Statement" file=${`statement-${range.from}-to-${range.to}`} columns=${statementColumns} rows=${value.rows} onOpen=${open} empty=${{ title: 'Nothing on these dates', body: 'Choose other dates to see more.' }} />
      <p>Owed on ${showDate(range.to)}: <strong>${php(value.closing)}</strong></p><//>`}<//>
    ${printing && value && html`<${StatementPaper} ...${{ store, ctx, account, range, onClose }} statement=${value} />`}
  <//><//>`;
}

export function ReceivableScreen({ store, ctx, run, navigate, params }) {
  const read = useLoad(async () => {
    const { account, hidden } = await owedAccount(store, { id: params.id, date: today() }, ctx);
    const parts = partsOf(store, ctx).parts.filter(({ part }) => account?.items.some((item) => item.part === part));
    const takes = parts.filter((source) => store.can('create', source.takes) && (!source.drawer || store.can('create', 'shift')));
    const drawer = takes.some((source) => source.drawer);
    const mine = account && payable(account).filter((item) => takes.some(({ part }) => part === item.part));
    return { account, hidden, drawer, mine, forCashier: parts.some((source) => source.drawer) && !store.can('create', 'shift'), methods: mine?.length ? await methodsOf(store, drawer) : [] };
  }, [store, params.id]);
  const back = html`<${Button} quiet onClick=${() => navigate('books-receivables')}>All accounts<//>`;
  if (!read.value) return html`<${Screen} title="Customer account"><${Loading} of=${read}>${() => null}<//><//>`;
  if (!read.value.account) return html`<${Screen} title="Customer account" more=${back}><${Empty} title="This customer is no longer on the list" body="They may have been merged with another entry." /><//>`;
  return html`<${AccountPage} ...${{ store, ctx, run, navigate, back }} data=${read.value} />`;
}

function AccountPage({ store, ctx, run, navigate, data, back }) {
  const { account, hidden, mine, methods } = data;
  const [asking, show] = useState('');
  const drawer = useShift(store, ctx);
  const takes = mine.length > 0;
  const facts = [account.phone, account.address, account.limit !== null && `credit limit ${php(account.limit)}, ${dec(account.left).cmp(dec(0)) < 0 ? `${php(dec(account.left).neg())} over it` : `${php(account.left)} left`}`].filter(Boolean).join(', ');
  return html`<${Screen} title=${account.name} sub=${facts} more=${html`<${Button} icon="print" onClick=${() => show('print')}>Print the statement<//>${back}`}
    main=${takes && html`<${Button} main disabled=${data.drawer && !drawer.shift} onClick=${() => show('collect')}>Receive a payment<//>`}><${Stack}>
    <${NotSeen} hidden=${hidden} />
    ${(takes ? data.drawer : data.forCashier && payable(account).length > 0) && html`<${DrawerNeeded} ...${{ ctx, drawer, navigate }} />`}
    <${KeyFigures} label="This account"><${KeyFigure} label="Owed now" type="money" value=${account.owed} /><${KeyFigure} label="Of that, late" type="money" value=${account.late} tone=${dec(account.late).cmp(dec(0)) > 0 ? 'wait' : undefined} note=${account.due && `Oldest due ${showDate(account.due)}`} /><//>
    ${account.items.length > 0 && html`<${Panel} title="Not paid yet"><${DataTable} caption="Not paid yet" columns=${itemColumns} rows=${account.items} rowKey=${(item) => item.key} onOpen=${(item) => navigate(...item.go)} /><//>`}
    <${Statement} ...${{ store, ctx, account, navigate }} printing=${asking === 'print'} onClose=${() => show('')} />
    ${asking === 'collect' && html`<${CollectDialog} ...${{ run, account: { ...account, items: mine }, methods }} drawer=${data.drawer && drawer} onClose=${() => show('')} />`}
  <//><//>`;
}
