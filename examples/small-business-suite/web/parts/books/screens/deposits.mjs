import {
  html, Button, DateInput, Dialog, Facts, Form, Loading, MoneyInput, Notice, Select, Stack, TextInput, useAction, useConfirm, useForm, useState, checkMoney, dec, money, showDate, KeyFigure, KeyFigures,
} from '../../../shell/kit.mjs';
import { CODES } from '../chart.mjs';
import { depositToBank, voidDeposit } from '../commands.mjs';
import { depositList } from '../reports.mjs';
import { useBalances, useChart } from './common.mjs';
import { OutOfDrawer, useShift } from './drawer.mjs';
import { FinalPaper, useFinal } from './final.mjs';
import { ReportPage } from './report.mjs';
import { VoidTag, plainName } from './vouchers.mjs';

const ON_HAND = [CODES.cash, CODES.chequesOnHand, CODES.cardClearing, CODES.eWallet];
const php = (value) => money(value, { currency: true });

const slipOf = (row) => [row.bank, row.reference].filter(Boolean).join(', ');

const feeColumn = { key: 'fee', title: 'Bank charge', type: 'money', total: true, value: (row) => (row.voided || !row.fee ? null : row.fee) };

const columns = (nameOf, rows) => [
  { key: 'number', title: 'Number' }, { key: 'date', title: 'Date', type: 'date' }, { key: 'fromAccount', title: 'From', value: (row) => plainName(nameOf(row.fromAccount)) }, { key: 'bankAccount', title: 'To', value: (row) => plainName(nameOf(row.bankAccount)) },
  { key: 'slip', title: 'Bank and slip', wrap: true, value: (row) => slipOf(row) + (row.voided ? ' (void)' : ''), render: (row) => html`${slipOf(row)}<${VoidTag} voided=${row.voided} />` },
  ...(rows.some((row) => row.fee > 0) ? [feeColumn] : []),
  { key: 'amount', title: 'Amount', type: 'money', total: true, value: (row) => (row.voided ? null : row.amount), render: (row) => (row.voided ? html`<s>${money(row.amount)}</s>` : money(row.amount)) },
];

/** What is still to be brought to the bank, by the books. */
function OnHand({ chart, balances }) {
  const held = ON_HAND.map((code) => [code, balances?.get(code)]).filter(([, value]) => value && !value.isZero());
  if (held.length === 0) return null;
  return html`<${KeyFigures} label="Not in the bank yet">${held.map(([code, value]) => html`<${KeyFigure} key=${code} label=${chart.nameOf(code)} type="money" value=${value} note="by the books, now" />`)}<//>`;
}

export function DepositsScreen({ store, ctx, run, navigate }) {
  const chart = useChart(store);
  const balances = useBalances(store);
  const [shown, setShown] = useState(null);
  const [adding, setAdding] = useState(false);
  return html`<${ReportPage} ...${{ store, ctx }} title="Bank deposits" sub="Cash, cheques and card money brought to the bank." name="deposit-list"
    main=${store.can('create', 'bankDeposit') && html`<${Button} main icon="plus" onClick=${() => setAdding(true)}>Deposit to the bank<//>`}
    load=${(range) => depositList(store, { ...range, all: true })} columns=${({ rows }) => columns(chart.nameOf, rows)} sort="-number" onOpen=${(row) => setShown(row)}
    filters=${html`<${OnHand} ...${{ chart, balances }} />`} empty=${{ title: 'No deposits on these days', body: 'Choose other days, or write a deposit.' }} />
    ${adding && html`<${DepositDialog} ...${{ store, ctx, run, chart, balances }} onClose=${() => setAdding(false)} />`}
    ${shown && html`<${ShowDeposit} ...${{ store, run, navigate }} deposit=${shown} nameOf=${chart.nameOf} onClose=${() => setShown(null)} />`}`;
}

function DepositDialog({ store, ctx, run, chart, balances, onClose }) {
  const form = useForm({
    draft: 'books-deposit', initial: { date: ctx.businessDate, from: CODES.cash, amount: '', fee: '', bankAccount: CODES.bank, bank: '', reference: '', note: '' },
    check: ({ amount, fee }) => ({ amount: checkMoney(amount, { required: true, min: '0.01' }), fee: checkMoney(fee) }),
    submit: async (values) => {
      await run(depositToBank, values, { saved: { title: `${php(values.amount)} deposited to ${values.bank.trim() || 'the bank'}`, detail: 'The deposit and its journal entry are saved. If it was a mistake, open it and void it.' } });
      onClose();
    },
  });
  const drawer = useShift(store, ctx);
  const { from, amount } = form.values;
  const held = balances?.get(from) ?? dec(0);
  const tooMuch = !checkMoney(amount) && amount && dec(amount).cmp(held) > 0;
  return html`<${Dialog} open title="Deposit to the bank" onClose=${onClose}>
    <${Loading} of=${chart}>${() => html`<${Form} form=${form} submitLabel="Save the deposit" onCancel=${onClose}>
      <${Select} label="From" required options=${chart.cash.filter((account) => account.value !== CODES.bank)} hint=${balances ? `The books show ${php(held)} there now.` : undefined} ...${form.field('from')} />
      <${OutOfDrawer} ...${{ drawer, from }} />
      <${MoneyInput} label="Amount" required ...${form.field('amount')} />
      ${tooMuch && html`<${Notice} tone="wait">This is more than the books show. Check the amount, or post the day first.<//>`}
      <${DateInput} label="Date" required ...${form.field('date')} />
      <${Select} label="To" required options=${chart.cash.filter((account) => account.value !== from)} ...${form.field('bankAccount')} />
      <${TextInput} label="Bank" ...${form.field('bank')} />
      <${TextInput} label="Slip number" ...${form.field('reference')} />
      <${MoneyInput} label="Bank charge" hint="Taken by the bank out of the amount, for card money for example." ...${form.field('fee')} />
    <//>`}<//>
  <//>`;
}

function ShowDeposit({ store, run, navigate, deposit, nameOf, onClose }) {
  const ask = useConfirm();
  const act = useAction();
  const final = useFinal(store, deposit);
  const cancel = async () => {
    const yes = await ask({ title: `Void ${deposit.number}?`, body: `${php(deposit.amount)} goes back to ${nameOf(deposit.fromAccount)}, dated today.`, confirmLabel: 'Void the deposit', danger: true, reason: 'Why is it voided?' });
    if (yes) await act.go(async () => { await run(voidDeposit, { deposit: deposit.id, reason: yes.reason }, { saved: { title: `${deposit.number} is void`, detail: 'The books hold the deposit and its opposite.' } }); onClose(); });
  };
  return html`<${Dialog} open title=${`Deposit ${deposit.number}`} onClose=${onClose} footer=${!deposit.voided && final === false && store.can('transition', 'bankDeposit', 'Void') && html`<${Button} danger busy=${act.busy} onClick=${cancel}>Void it<//>`}>
    <${Stack}>
      ${deposit.voided && html`<${Notice} tone="bad" title="This deposit is void">${deposit.voidReason}<//>`}
      ${final && !deposit.voided && html`<${FinalPaper} ...${{ store, navigate }} what="deposit" />`}
      <${Facts} items=${[['Date', showDate(deposit.date)], ['Amount', php(deposit.amount)], ['Bank charge', php(deposit.fee)], ['From', nameOf(deposit.fromAccount)], ['To', nameOf(deposit.bankAccount)], ['Bank', deposit.bank], ['Slip number', deposit.reference]]} />
    <//>
  <//>`;
}
