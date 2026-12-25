// Goods put aside for customers: the list, and one layaway with its goods, its deposits and what can be done with it.
import { html, Button, DataTable, Dialog, Facts, Form, KeyFigure, KeyFigures, Loading, Notice, Panel, Screen, Stack, TextInput, Choice, money, showDate, useForm, useLoad, useState } from '../../../shell/kit.mjs';
import { ListTable } from '../../hotel/screens/list-table.mjs';
import { loadSale, methodName, positionOf } from '../commands/money.mjs';
import { layaways } from '../reports.mjs';
import { ApprovalFields, approve, noApproval, withApproval } from './approve.mjs';
import { useCatalog } from './catalog.mjs';
import { SlipFields, checkSlip, chooseWay, moneyMethods } from './collect.mjs';
import { PAYMENT_KINDS, SALE_STATE, ShiftNotice, above, customerName, named, plural, said, useTill } from './common.mjs';
import { DepositFields, blankDeposit, checkDeposit, toDeposit } from './layaway-start.mjs';
import { cancelLayawayNoted, depositNoted, releaseNoted } from './noted.mjs';
import { PayDialog } from './sell-pay.mjs';
import { useAccount } from './sell-parts.mjs';
import { SlipPrint } from './slip.mjs';
import { EMPTY } from './ticket.mjs';

const isLate = (day, ctx) => Boolean(day) && day < ctx.businessDate;
const LISTED = [
  { key: 'number', title: 'Layaway', value: (r) => r.number ?? 'Not sent yet' }, { key: 'name', title: 'Customer' }, { key: 'date', title: 'Since', type: 'date' }, { key: 'pickUpBy', title: 'Pick up by', type: 'date' },
  { key: 'total', title: 'Total', type: 'money', total: true }, { key: 'paid', title: 'Paid', type: 'money', total: true }, { key: 'left', title: 'Left to pay', type: 'money', total: true },
];

export function Layaways({ store, ctx, navigate }) {
  const read = useLoad(() => layaways(store), [store]);
  const rows = read.value?.rows ?? [];
  const late = rows.filter((row) => isLate(row.pickUpBy, ctx)).length;
  return html`<${Screen} title="Layaways" wide sub="Goods put aside for a customer until they are paid">
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${rows.length > 0 && html`<${KeyFigures} label="Layaways"><${KeyFigure} label="Put aside" value=${rows.length} note=${late ? `${plural(late, 'is', 'are')} past the pick-up day` : undefined} /><${KeyFigure} label="Paid so far" type="money" value=${read.value.totals.paid} /><${KeyFigure} label="Left to pay" type="money" value=${read.value.totals.left} /><//>`}
      <${ListTable} caption="Layaways" file="layaways" columns=${LISTED} rows=${rows} capped=${read.value.capped} sort="pickUpBy" rowTone=${(row) => (isLate(row.pickUpBy, ctx) ? 'wait' : '')} onOpen=${(row) => navigate('pos-layaway', { id: row.id })} openLabel="Open layaway"
        empty=${{ title: 'Nothing is put aside', body: 'Ring up the goods on the Sell screen, then press Layaway.' }} />
    <//>`}<//>
  <//>`;
}

async function readLayaway(store, id) {
  const loaded = await loadSale(store, id);
  const { sale } = loaded;
  const [customer, items, methods] = await Promise.all([sale.Customer ? store.get(sale.Customer) : null, Promise.all(sale.Basket.lines.map((line) => store.get(line.item))), store.list('payMethod')]);
  const paid = positionOf(loaded).deposit;
  return {
    ...loaded, name: customerName(customer?.data), paid, left: paid.neg().add(sale.Basket.total), methods: new Map(methods.map((m) => [m.id, m.data])),
    goods: sale.Basket.lines.map((line, index) => ({ id: String(index), name: items[index]?.data.Name ?? 'Item', qty: line.qty, price: line.price, reason: line.priceReason ?? '' })),
  };
}

const goodsColumns = [{ key: 'name', title: 'Item', wrap: true }, { key: 'qty', title: 'Quantity', type: 'qty' }, { key: 'price', title: 'Price kept', type: 'money' }];
const paidColumns = (methods) => [
  { key: 'Number', title: 'Payment', value: (p) => p.Number ?? 'Not sent yet' }, { key: 'PaidAt', title: 'Time', type: 'datetime' }, { key: 'Kind', title: 'What', value: (p) => PAYMENT_KINDS[p.Kind] ?? p.Kind },
  { key: 'Method', title: 'Paid by', value: (p) => methodName(methods, p) }, { key: 'Amount', title: 'Amount', type: 'money' }, { key: 'Reference', title: 'Reference' },
];

export function Layaway({ store, ctx, run, navigate, params }) {
  const till = useTill(store, ctx);
  const { catalog } = useCatalog(store);
  const read = useLoad(() => readLayaway(store, params.id), [store, params.id]);
  const [open, setOpen] = useState('');
  const data = read.value;
  const sale = data?.sale;
  const close = () => setOpen('');
  const mayAct = sale?.state === 'Open' && Boolean(till.shift) && Boolean(catalog);
  const given = { store, ctx, run, data, me: till.me, staff: till.staff, catalog, onClose: close, onDone: () => { read.reload(); close(); } };
  return html`<${Screen} title=${sale ? named('Layaway', sale.Number) : 'Layaway'} sub=${data?.name}
    more=${sale && html`${sale.state === 'Open' && html`<${Button} icon="print" onClick=${() => setOpen('slip')}>Print the slip<//>`}${mayAct && above(data.left) && html`<${Button} icon="plus" onClick=${() => setOpen('deposit')}>Add a deposit<//>`}
      ${mayAct && html`<${Button} danger onClick=${() => setOpen('cancel')}>Cancel the layaway<//>`}<${Button} quiet onClick=${() => navigate('pos-layaways')}>All layaways<//>`}
    main=${mayAct && html`<${Button} main onClick=${() => setOpen('release')}>Hand over the goods<//>`}>
    <${Loading} of=${read}>${() => html`<${Stack}>
      ${sale.state === 'Open' && html`<${ShiftNotice} ...${{ till, ctx, navigate }} what="Goods can be handed over, and money received, only while your shift is open." />`}
      ${sale.state === 'Open' && isLate(sale.PickUpBy, ctx) && html`<${Notice} tone="wait" title="The pick-up day is over">The goods stay put aside until they are handed over or this layaway is cancelled.<//>`}
      ${sale.state === 'Cancelled' && html`<${Notice} tone="info" title="This layaway was cancelled">${sale.EndReason}<//>`}
      ${!['Open', 'Cancelled'].includes(sale.state) && html`<${Notice} tone="info" title="The goods were handed over" action=${html`<${Button} onClick=${() => navigate('pos-sale', { id: sale.id })}>Open the sale<//>`}>${SALE_STATE[sale.state]?.label ?? sale.state}<//>`}
      ${sale.state === 'Open' && html`<${KeyFigures} label="This layaway"><${KeyFigure} label="Total" type="money" value=${sale.Basket.total} /><${KeyFigure} label="Paid" type="money" value=${data.paid} /><${KeyFigure} label="Left to pay" type="money" value=${data.left} /><//>`}
      <${Facts} items=${[['Customer', data.name], ['Since', showDate(sale.BusinessDate)], ['Pick up by', sale.PickUpBy ? showDate(sale.PickUpBy) : 'No day set']]} />
      <${Panel} title="Goods put aside"><${DataTable} caption="Goods put aside" columns=${goodsColumns} rows=${data.goods} /><//>
      <${Panel} title="Money received"><${DataTable} caption="Money received" columns=${paidColumns(data.methods)} rows=${data.payments} empty=${{ title: 'Nothing was paid yet' }} /><//>
    <//>`}<//>
    ${open === 'slip' && html`<${SlipPrint} store=${store} sale=${sale.id} onClose=${close} />`}
    ${open === 'deposit' && html`<${DepositDialog} ...${given} />`}
    ${open === 'cancel' && html`<${CancelDialog} ...${given} />`}
    ${open === 'release' && html`<${ReleaseDialog} ...${given} onSold=${(id) => navigate('pos-sale', { id })} />`}
  <//>`;
}

function DepositDialog({ run, data, me, catalog, onDone, onClose }) {
  const methods = moneyMethods(catalog.methods);
  const methodOf = (id) => methods.find((m) => m.id === id);
  const form = useForm({
    initial: blankDeposit(methods),
    check: (v) => checkDeposit(methodOf(v.method), v, data.left, { required: true }),
    submit: async (v) => {
      await run(depositNoted, { sale: data.sale.id, by: me?.id, ...toDeposit(methodOf(v.method), v) }, {
        saved: ({ result: r }) => ({ title: `${money(v.amount, { currency: true })} received from ${data.name}`, detail: [above(r.change) && `Give ${money(r.change, { currency: true })} change.`, `${money(r.left, { currency: true })} is left to pay.`].filter(Boolean).join(' ') }),
      });
      onDone();
    },
  });
  return html`<${Dialog} open title="Add a deposit" onClose=${onClose}><${Form} form=${form} submitLabel="Save the deposit" onCancel=${onClose}><${Stack}>
    <p>${money(data.left, { currency: true })} is left to pay.</p><${DepositFields} form=${form} methods=${methods} label="Deposit" required />
  <//><//><//>`;
}

function ReleaseDialog({ store, ctx, run, data, me, staff, catalog, onSold, onClose }) {
  const account = useAccount(store, data.sale.Customer);
  const finish = async (payments, more = {}) => {
    const done = await run(withApproval(releaseNoted, more.as ?? null), { sale: data.sale.id, payments, by: me?.id, cashier: me?.id, approvedBy: more.approvedBy, dueDate: more.dueDate, log: more.log }, {
      saved: ({ result: r }) => ({ title: `The goods are for ${data.name} now`, detail: above(r.change) ? `Give ${money(r.change, { currency: true })} change.` : 'Everything is paid or on account.' }),
    });
    onSold(done.result.id);
  };
  const sums = { value: { totals: { total: data.left }, cut: 0 } };
  return html`<${PayDialog} ...${{ store, ctx, staff, catalog, account, sums, onClose }} ticket=${EMPTY} rooms=${false} title="Hand over the goods" back="Go back" submitLabel="Hand over the goods" onFinish=${finish} />`;
}

function CancelDialog({ store, ctx, run, data, me, staff, catalog, onDone, onClose }) {
  const methods = moneyMethods(catalog.methods);
  const methodOf = (id) => methods.find((m) => m.id === id);
  const back = above(data.paid);
  const form = useForm({
    initial: { reason: '', ...blankDeposit(methods), ...noApproval },
    check: (v) => (back ? checkSlip(methodOf(v.method), v) : {}),
    submit: async (v) => {
      const { approvedBy, as } = await approve(v, { store, ctx, staff });
      const reason = v.reason.trim();
      const refunds = back ? [{ method: v.method, reference: v.reference.trim(), bank: v.bank.trim(), chequeNumber: v.chequeNumber.trim() }] : undefined;
      const log = { action: 'Layaway cancelled', subject: `${named('Layaway', data.sale.Number)} of ${data.name}`, reason, ...(back ? { approved: 'DepositReturn' } : { approvedBy }), detail: money(data.sale.Basket.total, { currency: true }) };
      await run(withApproval(cancelLayawayNoted, as), { sale: data.sale.id, reason, approvedBy, refunds, by: me?.id, log }, {
        saved: said(back ? `Give back ${money(data.paid, { currency: true })}` : 'The layaway is cancelled', 'The goods can be sold again.'),
      });
      onDone();
    },
  });
  return html`<${Dialog} open title="Cancel the layaway?" onClose=${onClose}><${Form} form=${form} submitLabel=${back ? `Give back ${money(data.paid)}` : 'Cancel the layaway'} onCancel=${onClose} cancelLabel="Go back"><${Stack}>
    <p>${back ? `${money(data.paid, { currency: true })} was paid and is given back. ` : ''}The goods go back on the shelf.</p>
    <${TextInput} label="Why?" required autoFocus ...${form.field('reason')} />
    ${back && html`<${Choice} label="Money given back by" options=${methods.map((m) => ({ value: m.id, label: m.Name }))} ...${form.field('method')} onValue=${chooseWay(form)} /><${SlipFields} form=${form} method=${methodOf(form.values.method)} />`}
    <${ApprovalFields} ...${{ store, ctx, staff, form }} />
  <//><//><//>`;
}
