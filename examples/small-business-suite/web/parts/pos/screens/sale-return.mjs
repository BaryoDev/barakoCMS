import { html, Button, Checkbox, Choice, Dialog, Empty, Form, Notice, Panel, QuantityInput, Stack, TextInput, checkQuantity, dec, money, qty, useEffect, useForm, useState } from '../../../shell/kit.mjs';
import { returnGoods } from '../commands.mjs';
import { leftOf } from '../commands/after-sale.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { anyApprover } from '../../hotel/screens/approver.mjs';
import { ApprovalFields, approve, noApproval, withApproval } from './approve.mjs';
import { SlipFields, checkSlip, chooseWay, moneyMethods } from './collect.mjs';
import { above, named } from './common.mjs';
import { returnNoted } from './noted.mjs';

const wantedLines = (v) => Object.entries(v.back).filter(([, many]) => many && !checkQuantity(many) && above(many)).map(([line, many]) => ({ line, qty: many, damaged: Boolean(v.damaged[line]) }));

/** What the customer gets back, worked out by the same command that saves it. */
function useRefund({ store, ctx, staff }, sale, lines, method) {
  const [state, setState] = useState({ result: null, error: '' });
  const key = JSON.stringify([lines, method?.id]);
  useEffect(() => {
    if (lines.length === 0) { setState({ result: null, error: '' }); return undefined; }
    let on = true;
    returnGoods(store, { sale, lines, reason: 'To see the amount', approvedBy: anyApprover(staff), refunds: [{ method: method?.id, reference: '-' }] }, ctx)
      .then(({ result }) => on && setState({ result, error: '' }), (error) => on && setState({ result: null, error: error.message }));
    return () => { on = false; };
  }, [key]);
  return state;
}

const row = { display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(min(210px, 100%), 1fr))', gap: 'var(--gap) calc(var(--gap) * 2)', alignItems: 'center', padding: '12px 0', borderBottom: '1px solid var(--line)' };

export function ReturnDialog({ store, ctx, run, staff, me, methods, data, onDone, onClose }) {
  const { sale } = data;
  const open = data.lines.map((line) => ({ line, left: leftOf(data, line) })).filter(({ left }) => above(left));
  const offered = moneyMethods(methods);
  const methodOf = (id) => offered.find((m) => m.id === id);
  const form = useForm({
    initial: { back: {}, damaged: {}, reason: '', method: offered[0]?.id ?? '', reference: '', bank: '', chequeNumber: '', ...noApproval },
    check: (v) => {
      const wrong = open.find(({ line, left }) => v.back[line.id] && checkQuantity(v.back[line.id], { max: left.toString() }));
      return { back: wrong ? `Look at ${wrong.line.Description}: at most ${qty(wrong.left)} can come back.` : wantedLines(v).length === 0 && 'Type how many come back.', ...checkSlip(methodOf(v.method), v) };
    },
    submit: async (v) => {
      const who = await approve(v, { store, ctx, staff });
      const lines = wantedLines(v);
      const reason = v.reason.trim();
      const names = lines.map(({ line, qty: many }) => `${qty(many)} ${data.lines.find((l) => l.id === line).Description}`).join(', ');
      const done = await run(withApproval(returnNoted, who.as), {
        sale: sale.id, reason, approvedBy: who.approvedBy, cashier: me?.id, by: me?.id, lines, refunds: [{ method: v.method, reference: v.reference.trim(), bank: v.bank.trim(), chequeNumber: v.chequeNumber.trim() }],
        log: { action: 'Goods taken back', subject: named('Sale', sale.Number), reason, approved: 'Return', detail: names },
      }, { saved: ({ result: r }) => ({ title: above(r.refunded) ? `Give back ${money(r.refunded, { currency: true })}` : 'Goods taken back', detail: [names, above(r.offAccount) && `${money(r.offAccount, { currency: true })} is taken off what the customer owes`, above(r.offBill) && `${money(r.offBill, { currency: true })} is taken off the bill of the room`].filter(Boolean).join('. ') + ['.', ...r.warnings].join(' ') }) });
      onDone(done.result.id);
    },
  });
  const v = form.values;
  const method = methodOf(v.method);
  const refund = useRefund({ store, ctx, staff }, sale.id, wantedLines(v), method);
  if (open.length === 0) return html`<${Dialog} open title="Take goods back" onClose=${onClose}><${Empty} title="Everything came back already" /><//>`;
  const all = () => form.set({ back: Object.fromEntries(open.map(({ line, left }) => [line.id, left.toString()])) });
  return html`<${Dialog} open title=${`Take goods back from ${sale.Number ?? 'the new sale'}`} onClose=${onClose}><${Form} form=${form} submitLabel=${refund.result && above(refund.result.refunded) ? `Give back ${money(refund.result.refunded)}` : 'Take the goods back'} onCancel=${onClose}><${Stack}>
    <div><div style=${{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}><strong>How many come back?</strong><${Button} onClick=${all}>Everything<//></div>
      ${open.map(({ line, left }) => html`<div key=${line.id} style=${row}><span><strong>${line.Description}</strong><br /><span class="hint">${qty(left)} ${line.Unit}, ${money(dec(line.LineTotal).div(dec(line.Qty)).round(2))} each as paid</span></span>
        <span><${QuantityInput} label=${`Come back: ${line.Description}`} hideLabel buttons max=${left.toString()} value=${v.back[line.id] ?? ''} onValue=${(many) => form.set({ back: { ...v.back, [line.id]: many } })} />
          ${above(checkQuantity(v.back[line.id] ?? '') ? 0 : v.back[line.id] || 0) && html`<${Checkbox} label="Damaged, do not sell it again" value=${v.damaged[line.id]} onValue=${(on) => form.set({ damaged: { ...v.damaged, [line.id]: on } })} />`}</span></div>`)}
      ${form.errors.back && html`<p class="error">${form.errors.back}</p>`}</div>
    <${TextInput} label="Why does it come back?" required ...${form.field('reason')} />
    ${(!refund.result || above(refund.result.refunded)) && html`<${Choice} label="Money given back by" options=${offered.map((m) => ({ value: m.id, label: m.Name }))} ...${form.field('method')} onValue=${chooseWay(form)} /><${SlipFields} form=${form} method=${method} />`}
    ${refund.error && html`<p class="hint">${refund.error}</p>`}
    ${refund.result && html`<${Panel} title="What the customer gets"><${Sums} rows=${[['Paid for these goods', refund.result.total], above(refund.result.offAccount) && ['Taken off what is owed', dec(refund.result.offAccount).neg()], above(refund.result.offBill) && ['Taken off the bill of the room', dec(refund.result.offBill).neg()], ['Give back', refund.result.refunded, 'total']]} /><//>`}
    ${refund.result?.warnings.map((text) => html`<${Notice} key=${text} tone="wait">${text}<//>`)}
    <${ApprovalFields} ...${{ store, ctx, staff, form }} />
  <//><//><//>`;
}
