import {
  html, Screen, Button, Dialog, DataTable, DateInput, Facts, Form, Loading, MoneyInput, Notice, Row, SearchPicker, Select, SheetRows, SheetTable, Stack, StatusTag, TextInput,
  useAction, useConfirm, useForm, useLoad, useState, checkMoney, money, showDate, sum,
} from '../../../shell/kit.mjs';
import { CODES } from '../chart.mjs';
import { isInDrawer, payVoucher, voidVoucher, voucherRoom } from '../commands.mjs';
import { hasWrongDate, taxOn } from '../commands/common.mjs';
import { CommandError } from '../../../engine/errors.mjs';
import { ApproveDialog, withApproval } from '../../shared/approval-dialog.mjs';
import { voucherList } from '../reports.mjs';
import { dateText, typed, useChart, useShown } from './common.mjs';
import { OutOfDrawer, useShift } from './drawer.mjs';
import { Paper, ReportPage, Signatures } from './report.mjs';
import { FinalPaper, useFinal } from './final.mjs';

export const VoidTag = ({ row }) => row.voided && html` <${StatusTag} tone="bad">Void<//>`;
export const withVoid = (text, row) => (row.voided ? `${text} (void)` : text);
export const amountColumn = {
  key: 'amount', title: 'Amount', type: 'money', total: true, value: (row) => (row.voided ? null : row.amount), render: (row) => (row.voided ? html`<s>${money(row.amount)}</s>` : money(row.amount)),
};
/** Money out of a drawer has the day of its shift, so there is no date to choose. */
export function PaperDate({ form, drawer, from }) {
  const day = isInDrawer(from) && drawer.shift?.BusinessDate;
  if (day) return html`<p>Date: <strong>${showDate(day)}</strong>, the day of the shift. If the paper has another date, write it in the reference.</p>`;
  return html`<${DateInput} label="Date" required ...${form.field('date')} />`;
}
/** When the money of a void comes back. */
export const backOn = (ctx, { shift, date }) => (hasWrongDate(ctx, date) ? 'with the same date' : shift ? 'on the day of its shift' : 'dated today');
/** An account without its number, for a list that has little room. */
export const plainName = (name) => name.replace(/^[0-9]+ /, '');

const listColumns = (nameOf) => [
  { key: 'number', title: 'Number' }, { key: 'date', title: 'Date', type: 'date' }, { key: 'payee', title: 'Paid to' }, { key: 'purpose', title: 'For', wrap: true, value: (row) => withVoid(row.purpose, row), render: (row) => html`${row.purpose}<${VoidTag} row=${row} />` },
  { key: 'paidFrom', title: 'Paid from', value: (row) => plainName(nameOf(row.paidFrom)) },
  amountColumn,
];

export function VouchersScreen({ store, ctx, run, navigate, params }) {
  const { nameOf } = useChart(store);
  const [shown, setShown] = useShown(params, () => navigate('books-vouchers'));
  return html`<${ReportPage} ...${{ store, ctx }} title="Money paid out" sub="One voucher for each time cash or bank money leaves the business. Void vouchers stay in the list and out of the total." name="voucher-list"
    main=${html`<${Button} main icon="plus" onClick=${() => navigate('books-voucher')}>Pay money out<//>`}
    load=${(range) => voucherList(store, { ...range, all: true })} columns=${() => listColumns(nameOf)} sort="-number" onOpen=${(row) => setShown(row.id)}
    empty=${{ title: 'No money was paid out on these days', body: 'Choose other days, or write a voucher.' }} />
    ${shown && html`<${VoucherDialog} ...${{ store, ctx, run, navigate, nameOf }} id=${shown} onClose=${() => setShown('')} />`}`;
}

function VoucherDialog({ store, ctx, run, navigate, nameOf, id, onClose }) {
  const read = useLoad(async () => (await voucherList(store, { all: true })).rows.find((row) => row.id === id) ?? null, [store, id]);
  const [printing, setPrinting] = useState(false);
  const ask = useConfirm();
  const act = useAction();
  const voucher = read.value;
  const final = useFinal(store, voucher);
  const columns = [
    { key: 'account', title: 'Account', value: (line) => nameOf(line.Account), wrap: true }, { key: 'Memo', title: 'Note', wrap: true }, { key: 'Amount', title: 'Amount', type: 'money', total: true },
  ];
  const facts = voucher && [['Date', dateText(voucher.date)], ['Paid to', voucher.payee], ['For', voucher.purpose], ['Paid from', nameOf(voucher.paidFrom)], voucher.reference && ['Cheque or reference number', voucher.reference], voucher.by && ['Written by', voucher.by]].filter(Boolean);
  const cancel = async () => {
    const yes = await ask({ title: `Void ${voucher.number}?`, body: `${money(voucher.amount, { currency: true })} to ${voucher.payee} goes back to where it was paid from, ${backOn(ctx, voucher)}.`, confirmLabel: 'Void the voucher', danger: true, reason: 'Why is it voided?' });
    if (yes) await act.go(() => run(voidVoucher, { voucher: id, reason: yes.reason }, { saved: { title: `${voucher.number} is void`, detail: 'The books hold the voucher and its opposite.' } }));
  };
  if (printing) {
    return html`<${Paper} ...${{ store, ctx }} name="cash-voucher" title="Cash voucher" number=${voucher.number} onClose=${() => setPrinting(false)}>
      ${voucher.voided && html`<${SheetRows} rows=${[[`VOID: ${voucher.voidReason}`, undefined, 'strong']]} />`}
      <${SheetRows} rows=${facts} /><${SheetTable} columns=${columns} rows=${voucher.lines} />
      <${Signatures} names=${['Prepared by', 'Approved by', 'Received by']} />
    <//>`;
  }
  const footer = voucher && html`${!voucher.voided && final === false && store.can('transition', 'cashVoucher', 'Void') && html`<${Button} danger busy=${act.busy} onClick=${cancel}>Void it<//>`}<${Button} main icon="print" onClick=${() => setPrinting(true)}>Print<//>`;
  return html`<${Dialog} open title=${voucher ? `Voucher ${voucher.number}` : 'Voucher'} onClose=${onClose} footer=${footer}>
    <${Loading} of=${read}>${() => (voucher ? html`<${Stack}>
      ${voucher.voided && html`<${Notice} tone="bad" title="This voucher is void">${voucher.voidReason}<//>`}
      ${final && !voucher.voided && html`<${FinalPaper} ...${{ store, navigate }} what="voucher" />`}
      <${Facts} items=${facts} /><${DataTable} caption="What it paid" columns=${columns} rows=${voucher.lines} rowKey=${(line) => voucher.lines.indexOf(line)} phone="cards" />
    <//>` : html`<${Notice} tone="wait">This voucher is no longer there.<//>`)}<//>
  <//>`;
}

const oneLine = (id) => ({ id, account: '', amount: '', memo: '' });

function checkVoucher({ payee, purpose, lines }) {
  const bad = lines.findIndex((line) => !line.account || checkMoney(line.amount, { required: true, min: '0.01' }));
  const line = lines[bad];
  return {
    payee: !payee.trim() && 'Write who is paid.', purpose: !purpose.trim() && 'Write what the money is for.',
    lines: line && `${lines.length > 1 ? `Line ${bad + 1}: ` : ''}${line.account ? checkMoney(line.amount, { required: true, min: '0.01' }) : 'Choose what kind of cost it is.'}`,
  };
}

function CostLines({ form, ctx, options }) {
  const { lines } = form.values;
  const put = (make) => form.set((values) => ({ lines: make(values.lines) }));
  const set = (id, name) => (value) => put((list) => list.map((line) => (line.id === id ? { ...line, [name]: value } : line)));
  const several = lines.length > 1;
  return html`<${Stack} tight>
    ${lines.map((line, index) => html`<div key=${line.id} style=${{ display: 'flex', flexWrap: 'wrap', gap: '8px', alignItems: 'end' }}>
      <div style=${{ flex: '3 1 260px', minWidth: 0 }}><${SearchPicker} label=${several ? `Kind of cost, line ${index + 1}` : 'Kind of cost'} value=${line.account} onValue=${set(line.id, 'account')} options=${options} placeholder="Rent, supplies, fuel" /></div>
      <div style=${{ flex: '1 1 150px', minWidth: 0 }}><${MoneyInput} label=${several ? `Amount, line ${index + 1}` : 'Amount'} value=${line.amount} onValue=${set(line.id, 'amount')} /></div>
      ${several && html`<div style=${{ flex: '2 1 160px', minWidth: 0 }}><${TextInput} label="Note" value=${line.memo} onValue=${set(line.id, 'memo')} /></div>
        <${Button} quiet icon="trash" aria-label=${`Remove line ${index + 1}`} onClick=${() => put((list) => list.filter((other) => other.id !== line.id))} />`}
    </div>`)}
    ${form.errors.lines && html`<p class="error" role="alert">${form.errors.lines}</p>`}
    <${Row}><${Button} quiet icon="plus" onClick=${() => put((list) => [...list, oneLine(ctx.id())])}>Split over another kind of cost<//><//>
  <//>`;
}

const wordsOf = ({ limit, paid }) => (paid.isZero() ? '' : `You already paid out ${money(paid, { currency: true })} on this date. `)
  + `Above ${money(limit, { currency: true })} in a day, the owner or a supervisor is asked to approve.`;

/** A clerk's large amount waits here for the owner or a supervisor. What was typed stays in the form behind it. */
function useLargeAmount({ store, ctx, date }) {
  const read = useLoad(async () => ({ room: await voucherRoom(store, ctx, date), staff: (await store.list('staff')).map(({ id, data }) => ({ id, ...data })) }), [store, date]);
  const [asked, setAsked] = useState(null);
  const { room = null, staff = [] } = read.value ?? {};
  const isLarge = (total) => Boolean(room) && total.cmp(room.left) > 0;
  const ask = (question) => new Promise((resolve, reject) => { setAsked({ ...question, resolve, reject }); });
  const stop = () => { asked.reject(new CommandError('Nothing was paid. This amount needs the approval of the owner or a supervisor.')); setAsked(null); };
  const box = asked && html`<${ApproveDialog} ...${{ store, ctx, staff }} title=${asked.title} submitLabel="Approve and pay" onYes=${async (who) => asked.resolve(await asked.onYes(who))} onClose=${stop}>
    <p>${wordsOf(room)}</p><//>`;
  return { box, ask, isLarge, words: room && wordsOf(room) };
}

/** The VAT on the supplier's bill, asked only on a day the business can claim it. What was typed for another day is never dropped without a word. */
function VatToClaim({ form, tax }) {
  if (tax.loading && !tax.value) return null;
  if (tax.value?.VatRegistered) {
    return html`<${MoneyInput} label="VAT you can claim" hint="Only if the supplier's bill shows VAT. Write the amounts above without it; it is added here." ...${form.field('inputVat')} />`;
  }
  const vat = typed(form.values.inputVat);
  if (vat.isZero()) return html`<p class="hint">Write the whole amount you pay. This business is not registered for VAT on this date, so VAT on the bill is part of the cost.</p>`;
  const add = () => form.set((values) => ({ inputVat: '', lines: [{ ...values.lines[0], amount: typed(values.lines[0].amount).add(vat).toFixed(2) }, ...values.lines.slice(1)] }));
  return html`<${Notice} tone="wait" title="No VAT can be claimed on this date" action=${html`<${Button} quiet onClick=${add}>Add it to the cost<//>`}>This business is not registered for VAT on this date. The ${money(vat, { currency: true })} you wrote as VAT is part of the cost.<//>`;
}

/** Money out: who, what for, from where. The journal entry is made with it. */
export function VoucherForm({ store, ctx, run, navigate }) {
  const chart = useChart(store, ctx);
  const form = useForm({
    draft: 'books-voucher', initial: { date: ctx.businessDate, payee: '', purpose: '', paidFrom: CODES.cash, reference: '', inputVat: '', fund: '', lines: [oneLine('1')] },
    check: checkVoucher,
    submit: async ({ lines, fund, inputVat, ...values }) => {
      const input = { ...values, date, inputVat: inputVat || undefined, lines: lines.map(({ id, ...line }) => ({ ...line, fund: fund || undefined })) };
      const paid = sum([...lines.map((line) => typed(line.amount)), typed(inputVat)]);
      const total = money(paid, { currency: true });
      if (!tax.loading && !tax.value?.VatRegistered && !typed(inputVat).isZero()) throw new CommandError('No VAT can be claimed on this date. Add it to the cost first.');
      const pay = ({ approvedBy, reason, as = null } = {}) => run(withApproval(payVoucher, as), { ...input, approvedBy, approvalReason: reason }, { saved: { title: `${total} paid to ${values.payee.trim()}`, detail: 'The voucher and its journal entry are saved. If it was a mistake, void it.' } });
      if (large.isLarge(paid) && input.date !== ctx.businessDate) throw new CommandError('An amount that needs an approval is paid with the date of today.', { field: 'date' });
      const { result } = await (large.isLarge(paid) ? large.ask({ title: `Pay ${total} to ${values.payee.trim()}?`, onYes: pay }) : pay());
      navigate('books-vouchers', { id: result.id });
    },
  });
  const drawer = useShift(store, ctx);
  const date = (isInDrawer(form.values.paidFrom) && drawer.shift?.BusinessDate) || form.values.date;
  const tax = useLoad(() => taxOn(store, date), [store, date]);
  const large = useLargeAmount({ store, ctx, date });
  const total = sum([...form.values.lines.map((line) => typed(line.amount)), typed(form.values.inputVat)]);
  return html`<${Screen} title="Pay money out" sub="Cash or bank money that leaves the business. What you type is kept on this device until you save.">
    <${Loading} of=${chart}>${() => html`<${Form} form=${form} submitLabel=${total.isZero() ? 'Save the voucher' : `Pay ${money(total, { currency: true })}`} hotkey="F9" onCancel=${() => navigate('books-vouchers')} cancelLabel="Back to the list">
      <${PaperDate} ...${{ form, drawer }} from=${form.values.paidFrom} />
      <${TextInput} label="Paid to" required ...${form.field('payee')} />
      <${TextInput} label="What for" required ...${form.field('purpose')} />
      <${CostLines} ...${{ form, ctx }} options=${chart.spending} />
      <${VatToClaim} ...${{ form, tax }} />
      <${Select} label="Paid from" required options=${chart.cash} ...${form.field('paidFrom')} />
      <${OutOfDrawer} drawer=${drawer} from=${form.values.paidFrom} />
      <${TextInput} label="Cheque or reference number" ...${form.field('reference')} />
      ${large.isLarge(total) && html`<p class="hint">${large.words}</p>`}
      ${chart.funds.length > 0 && html`<${Select} label="Fund" options=${[{ value: '', label: 'None' }, ...chart.funds]} ...${form.field('fund')} />`}
    <//>`}<//>
    ${large.box}
  <//>`;
}
