import { html, Dialog, Form, Stack, Checkbox, TextInput, Panel, Notice, useForm, useEffect, useState, sum, money } from '../../../shell/kit.mjs';
import { applyDiscount } from '../commands.mjs';
import { isUsual, noDiscountWhy } from '../commands/discounts.mjs';
import { Approver, anyApprover, noApproval, runAgreed } from './approver.mjs';
import { DiscountFields, checkDiscount, isByHand, noDiscount, toDiscount } from './discount.mjs';
import { knownDiscount, withKnown } from './bill-charge.mjs';
import { pricedSteps } from './price.mjs';
import { Sums } from './sums.mjs';
import { DISCOUNT_KINDS, billOf, dayText, plural } from './common.mjs';

/** What the bill comes to once the new lines are in and the ones they replace are out. */
async function change(store, input, ctx, lines) {
  const { steps, result } = await applyDiscount(store, input, ctx);
  const made = await pricedSteps(store, steps);
  const gone = new Set(steps.filter((s) => s.op === 'transition' && s.transition === 'Void').map((s) => s.id));
  const now = sum(lines.map((l) => l.LineTotal));
  return { replaced: result.replaced ?? [], now, next: sum(lines.filter((l) => !gone.has(l.id)).map((l) => l.LineTotal)).add(sum(made.map((l) => l.LineTotal))) };
}

const sizeOf = (r) => [Number(r.percentOff) && ` of ${r.percentOff} percent`, Number(r.amountOff) && ` of ${money(r.amountOff)}`].filter(Boolean).join(', then');
const oldText = (r) => `${DISCOUNT_KINDS[r.kind] ?? r.kind}${sizeOf(r)} on ${plural(r.charges, 'charge')}, ${money(r.off, { currency: true })}`;

export function DiscountDialog({ store, ctx, run, data, lists, onClose }) {
  const { booking } = data;
  const lines = data.lines.filter((l) => l.Kind !== 'Deduction' && !l.isReversal && !l.isReversed);
  const known = knownDiscount(data.lines);
  const hasOne = (l) => (l.DiscountKind ?? 'None') !== 'None';
  const discounted = lines.some(hasOne);
  const itemOf = (l) => lists.item.find((i) => i.id === l.Item);
  const whyNot = (kind, l) => (kind !== 'None' ? noDiscountWhy(kind, l, itemOf(l)) : hasOne(l) ? '' : 'has no discount');
  /** Until a box is ticked by hand, the ticks are the charges this kind of discount is meant for. */
  const ticked = (v) => lines.filter((l) => !whyNot(v.discount.kind, l) && (v.lines ? v.lines.includes(l.id) : v.discount.kind === 'None' || isUsual(v.discount.kind, l, itemOf(l)))).map((l) => l.id);
  const people = String((booking.Adults || 1) + (booking.Children || 0));
  const form = useForm({
    initial: { discount: { ...noDiscount, people }, lines: null, reason: '', ...noApproval },
    check: (v) => ({ discount: v.discount.kind === 'None' && !discounted ? 'Choose a discount.' : checkDiscount(v.discount), lines: ticked(v).length ? '' : 'Tick at least one charge.' }),
    submit: async (v) => {
      await runAgreed({ store, ctx, run, staff: lists.staff }, applyDiscount, toInput(v, false), v, isByHand(v.discount), { saved: { title: v.discount.kind === 'None' ? `Discount taken off ${billOf(booking)}` : `Discount given on ${billOf(booking)}`, detail: 'The earlier charges stay in the record.' } });
      onClose();
    },
  });
  const toInput = (v, draft) => ({ booking: booking.id, discount: toDiscount(v.discount, { draft }), lines: ticked(v), reason: v.reason.trim() || (draft ? 'Discount' : ''), ...(draft && { approvedBy: anyApprover(lists.staff) }) });
  const v = form.values;
  const [price, setPrice] = useState(null);
  const key = JSON.stringify([v.discount, v.lines]);
  useEffect(() => {
    let on = true;
    const timer = setTimeout(() => (ticked(v).length ? change(store, toInput(v, true), ctx, data.lines) : Promise.resolve(null)).then((p) => on && setPrice(p), (e) => on && setPrice({ error: e.message })), 200);
    return () => { on = false; clearTimeout(timer); };
  }, [key]);
  const discount = form.field('discount');
  const tick = (id, on) => form.set({ lines: on ? [...ticked(v), id] : ticked(v).filter((x) => x !== id) });
  return html`<${Dialog} open title="Give a discount" onClose=${onClose}>
    ${lines.length === 0 ? html`<${Notice} tone="info" title="There is no charge to discount" />` : html`
    <${Form} form=${form} submitLabel="Save the discount" onCancel=${onClose}><${Stack}>
      <${DiscountFields} ...${discount} onValue=${(next) => discount.onValue(withKnown(known)(next))} />
      ${price?.replaced?.length > 0 && html`<${Notice} tone="wait" title=${v.discount.kind === 'None' ? 'The discount already given is taken off' : 'This takes the place of the discount already given'}>${price.replaced.map(oldText).join('. ')}.<//>`}
      <fieldset><legend><strong>Which charges?</strong></legend>
        ${lines.map((l) => { const why = whyNot(v.discount.kind, l); return html`<${Checkbox} key=${l.id} name="lines" label=${`${l.Description}, ${dayText(l.BusinessDate)}, ${money(l.Gross)}`} disabled=${Boolean(why)}
          hint=${why && v.discount.kind !== 'None' ? `${why[0].toUpperCase()}${why.slice(1)}.` : ''} value=${ticked(v).includes(l.id)} onValue=${(on) => tick(l.id, on)} />`; })}
        ${form.errors.lines && html`<p class="error">${form.errors.lines}</p>`}
      </fieldset>
      <${TextInput} label="Reason" required placeholder="Senior ID shown at check-in" ...${form.field('reason')} />
      <${Approver} ...${{ store, ctx, form, staff: lists.staff }} when=${isByHand(v.discount)} />
      ${price && (v.discount.kind !== 'None' || discounted) && html`<${Panel} title="The bill">${price.error ? html`<p class="hint">${price.error}</p>` : html`<${Sums} rows=${[['Charges now', price.now], ['After the discount', price.next, 'total'], ['Difference', price.next.sub(price.now), 'note']]} />`}<//>`}
    <//><//>`}
  <//>`;
}
