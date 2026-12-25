// Putting the goods of a sale aside for a customer, with or without a first deposit.
import { html, Button, Choice, Columns, DateInput, Dialog, Form, MoneyInput, Notice, Stack, checkMoney, dec, money, useForm } from '../../../shell/kit.mjs';
import { ApprovalFields, approve, isManager, noApproval, withApproval } from './approve.mjs';
import { SlipFields, checkSlip, chooseWay, moneyMethods } from './collect.mjs';
import { above } from './common.mjs';
import { layawayNoted } from './noted.mjs';
import { loweredLog, needsApproval, toInput } from './ticket.mjs';

export const blankDeposit = (methods) => ({ method: methods[0]?.id ?? '', amount: '', tendered: '', reference: '', bank: '', chequeNumber: '' });
const readable = (text) => Boolean(text) && !checkMoney(text, { min: 0 });

/** The messages for a deposit that may be at most `left`. An empty amount is no deposit, and is wrong only where one is `required`. */
export function checkDeposit(method, v, left, { required = false } = {}) {
  if (!v.amount) return { amount: required && 'Type the amount.' };
  const amount = checkMoney(v.amount, { min: 0 }) || (!above(v.amount) ? 'Type an amount above zero.' : dec(v.amount).cmp(dec(left)) > 0 && `Only ${money(left)} is left to pay.`);
  const short = method?.Kind === 'Cash' && readable(v.tendered) && readable(v.amount) && dec(v.tendered).cmp(dec(v.amount)) < 0;
  return { amount, tendered: short && 'This is less than the deposit.', ...checkSlip(method, v) };
}

export const toDeposit = (method, v) => ({
  method: v.method, amount: v.amount, ...(method?.Kind === 'Cash' ? { tendered: v.tendered || undefined } : { reference: v.reference.trim(), bank: v.bank.trim(), chequeNumber: v.chequeNumber.trim() }),
});

export function DepositFields({ form, methods, label, required = false }) {
  const v = form.values;
  const method = methods.find((m) => m.id === v.method);
  const change = method?.Kind === 'Cash' && readable(v.tendered) && readable(v.amount) ? dec(v.tendered).sub(dec(v.amount)) : null;
  return html`<${Stack}>
    <${Choice} label="Paid by" options=${methods.map((m) => ({ value: m.id, label: m.Name }))} ...${form.field('method')} onValue=${chooseWay(form)} />
    <${Columns} min=${170}><${MoneyInput} label=${label} required=${required} min="0" ...${form.field('amount')} />
      ${method?.Kind === 'Cash' && html`<${MoneyInput} label="Cash received" min="0" hint="Fill this in to see the change." ...${form.field('tendered')} />`}<//>
    <${SlipFields} form=${form} method=${method} />
    ${change && change.cmp(0) >= 0 && html`<p role="status" style=${{ fontSize: '1.75rem', fontWeight: 650 }}>Change ${money(change)}</p>`}
  <//>`;
}

export function LayawayDialog({ store, ctx, run, staff, me, ticket, sums, catalog, account, onCustomer, onSaved, onClose }) {
  const methods = moneyMethods(catalog.methods);
  const total = sums.value.totals.total;
  // An approval given on a held sale is for that sale only.
  const asks = !isManager(ctx) && needsApproval(ticket.ticket ? { ...ticket, approval: '' } : ticket, sums.value.cut);
  const methodOf = (id) => methods.find((m) => m.id === id);
  const form = useForm({
    initial: { ...blankDeposit(methods), pickUpBy: '', ...noApproval },
    check: (v) => checkDeposit(methodOf(v.method), v, total),
    submit: async (v) => {
      const { approvedBy, as } = asks ? await approve(v, { store, ctx, staff }) : {};
      const done = await run(withApproval(layawayNoted, as ?? null), {
        ...toInput(ticket, me?.id), ticket: ticket.ticket || undefined, by: me?.id, log: loweredLog(ticket), approvedBy, pickUpBy: v.pickUpBy || undefined, deposit: v.amount ? toDeposit(methodOf(v.method), v) : undefined,
      }, { saved: ({ result: r }) => ({ title: `Put aside for ${account.name}`, detail: [above(r.change) && `Give ${money(r.change, { currency: true })} change.`, `${money(r.left, { currency: true })} is left to pay.`].filter(Boolean).join(' ') }) });
      onSaved(done.result.id);
    },
  });
  if (!account.id) {
    return html`<${Dialog} open size="small" title="Layaway" onClose=${onClose} footer=${html`<${Button} onClick=${onClose}>Go back<//>`}>
      <${Notice} tone="wait" title="Who are the goods for?" action=${html`<${Button} main onClick=${onCustomer}>Choose the customer<//>`}>Goods are put aside only for a named customer.<//><//>`;
  }
  return html`<${Dialog} open title=${`Layaway for ${account.name}`} onClose=${onClose}><${Form} form=${form} submitLabel="Put the goods aside" onCancel=${onClose} cancelLabel="Back to the sale"><${Stack}>
    <${Notice} tone="info" title=${`The goods come to ${money(total, { currency: true })}`}>They stay in the shop at this price until they are paid, and are not sold to anybody else.<//>
    <${DateInput} label="To be picked up by" min=${ctx.businessDate} ...${form.field('pickUpBy')} />
    <${DepositFields} form=${form} methods=${methods} label="Deposit now" />
    ${asks && html`<${Notice} tone="wait" title="The lower price needs an approval">${money(sums.value.cut, { currency: true })} is taken off these goods. A supervisor has to agree.<//><${ApprovalFields} ...${{ store, ctx, staff, form }} />`}
  <//><//><//>`;
}
