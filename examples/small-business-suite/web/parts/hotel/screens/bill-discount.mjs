import { html, Dialog, Form, Stack, Checkbox, TextInput, Panel, Notice, useForm, useEffect, useState, sum, money } from '../../../shell/kit.mjs';
import { applyDiscount } from '../commands.mjs';
import { Approver, anyApprover, noApproval, runAgreed } from './approver.mjs';
import { DiscountFields, checkDiscount, isByHand, noDiscount, toDiscount } from './discount.mjs';
import { knownDiscount, withKnown } from './bill-charge.mjs';
import { priceOf } from './price.mjs';
import { Sums } from './sums.mjs';
import { DISCOUNT_KINDS, billOf, dayText, plural } from './common.mjs';

/** What the bill comes to once the new lines are in and the ones they replace are out. */
async function change(store, input, ctx, lines) {
  const made = await priceOf(store, applyDiscount, input, ctx);
  const { steps, result } = await applyDiscount(store, input, ctx);
  const gone = new Set(steps.filter((s) => s.op === 'transition' && s.transition === 'Void').map((s) => s.id));
  const now = sum(lines.map((l) => l.LineTotal));
  return { replaced: result.replaced ?? [], now, next: sum(lines.filter((l) => !gone.has(l.id)).map((l) => l.LineTotal)).add(sum(made.map((l) => l.LineTotal))) };
}

const oldText = (r) => `${DISCOUNT_KINDS[r.kind] ?? r.kind}${Number(r.percentOff) ? ` of ${r.percentOff} percent` : ''} on ${plural(r.charges, 'charge')}, ${money(r.off, { currency: true })}`;

export function DiscountDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const lines = data.lines.filter((l) => l.Kind !== 'Deduction' && !l.isReversal && !l.isReversed);
  const known = knownDiscount(data.lines);
  const discounted = lines.some((l) => (l.DiscountKind ?? 'None') !== 'None');
  const people = String((booking.Adults || 1) + (booking.Children || 0));
  const form = useForm({
    initial: { discount: { ...noDiscount, people }, lines: lines.map((l) => l.id), reason: '', ...noApproval },
    check: (v) => ({ discount: v.discount.kind === 'None' && !discounted ? 'Choose a discount.' : checkDiscount(v.discount), lines: v.lines.length ? '' : 'Tick at least one charge.' }),
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, applyDiscount, toInput(v, false), v, isByHand(v.discount), { saved: { title: v.discount.kind === 'None' ? `Discount taken off ${billOf(booking)}` : `Discount given on ${billOf(booking)}`, detail: 'The earlier charges stay in the record.' } });
      onClose();
    },
  });
  const toInput = (v, draft) => ({ booking: booking.id, discount: toDiscount(v.discount, { draft }), lines: v.lines.length === lines.length ? 'all' : v.lines, reason: v.reason.trim() || (draft ? 'Discount' : ''), ...(draft && { approvedBy: anyApprover(lists.staff) }) });
  const v = form.values;
  const [price, setPrice] = useState(null);
  const key = JSON.stringify([v.discount, v.lines]);
  useEffect(() => {
    let on = true;
    const timer = setTimeout(() => (v.lines.length ? change(store, toInput(v, true), ctx, data.lines) : Promise.resolve(null)).then((p) => on && setPrice(p), (e) => on && setPrice({ error: e.message })), 200);
    return () => { on = false; clearTimeout(timer); };
  }, [key]);
  const discount = form.field('discount');
  const tick = (id, on) => form.set({ lines: on ? [...v.lines, id] : v.lines.filter((x) => x !== id) });
  return html`<${Dialog} open title="Give a discount" onClose=${onClose}>
    ${lines.length === 0 ? html`<${Notice} tone="info" title="There is no charge to discount" />` : html`
    <${Form} form=${form} submitLabel="Save the discount" onCancel=${onClose}><${Stack}>
      <${DiscountFields} ...${discount} onValue=${(next) => discount.onValue(withKnown(known)(next))} />
      ${price?.replaced?.length > 0 && html`<${Notice} tone="wait" title=${v.discount.kind === 'None' ? 'The discount already given is taken off' : 'This takes the place of the discount already given'}>${price.replaced.map(oldText).join('. ')}.<//>`}
      <fieldset><legend><strong>Which charges?</strong></legend>
        ${lines.map((l) => html`<${Checkbox} key=${l.id} name="lines" label=${`${l.Description}, ${dayText(l.BusinessDate)}, ${money(l.Gross)}`} value=${v.lines.includes(l.id)} onValue=${(on) => tick(l.id, on)} />`)}
        ${form.errors.lines && html`<p class="error">${form.errors.lines}</p>`}
      </fieldset>
      <${TextInput} label="Reason" required placeholder="Senior ID shown at check-in" ...${form.field('reason')} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${isByHand(v.discount)} />
      ${price && (v.discount.kind !== 'None' || discounted) && html`<${Panel} title="The bill">${price.error ? html`<p class="hint">${price.error}</p>` : html`<${Sums} rows=${[['Charges now', price.now], ['After the discount', price.next, 'total'], ['Difference', price.next.sub(price.now), 'note']]} />`}<//>`}
    <//><//>`}
  <//>`;
}
