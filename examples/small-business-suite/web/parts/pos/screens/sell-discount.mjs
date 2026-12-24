// A discount in two steps: which one, then the ID with the sum written out, so that the cashier can explain it to the customer.
import { html, Button, Checkbox, Choice, Columns, Dialog, Form, MoneyInput, Notice, Panel, QuantityInput, Stack, Stepper, TextInput, checkMoney, checkQuantity, dec, money, qty, sum, useEffect, useForm, useState } from '../../../shell/kit.mjs';
import { STATUTORY, quote } from '../commands/pricing.mjs';
import { anyApprover } from '../../hotel/screens/approver.mjs';
import { Sums } from '../../hotel/screens/sums.mjs';
import { ApprovalFields, approve, noApproval } from './approve.mjs';
import { quick } from './catalog.mjs';
import { DISCOUNT_KINDS, above, below } from './common.mjs';
import { toInput } from './ticket.mjs';

const KINDS = [
  { kind: 'Senior', title: 'Senior citizen', sub: 'Needs the senior ID' }, { kind: 'PWD', title: 'Person with disability', sub: 'Needs the PWD ID' },
  { kind: 'Promo', title: 'Promo or special price', sub: 'A supervisor approves it' }, { kind: 'Athlete', title: 'National athlete', sub: 'Needs the athlete ID' },
];

export function DiscountDialog(props) {
  const { ticket, change, onClose } = props;
  const [kind, setKind] = useState('');
  if (kind) return html`<${CardStep} key=${kind} ...${props} kind=${kind} onBack=${() => setKind('')} />`;
  const off = () => { change({ discount: null }); onClose(); };
  return html`<${Dialog} open title="Discount" onClose=${onClose} footer=${ticket.discount && html`<${Button} onClick=${off}>Take the discount off<//>`}><${Stack}>
    <${Stepper} steps=${['Which discount', 'ID and sum']} current=${0} />
    <div style=${{ display: 'grid', gap: 'var(--gap)' }}>${KINDS.map((k, i) => html`<${Button} key=${k.kind} big hotkey=${`F${i + 1}`} onClick=${() => setKind(k.kind)}><span style=${{ display: 'grid', textAlign: 'left' }}><strong>${k.title}</strong><small>${k.sub}</small></span><//>`)}</div>
  <//><//>`;
}

const byLaw = (kind) => STATUTORY.includes(kind);

function toDiscount(kind, v, draft) {
  if (byLaw(kind)) return { kind, id: v.id.trim() || (draft ? 'TO FOLLOW' : ''), name: v.name.trim(), ...(v.elsewhere && !checkMoney(v.usedElsewhere) ? { usedElsewhere: v.usedElsewhere } : {}) };
  const part = v.way === 'percent' ? { percentOff: v.percentOff } : { amountOff: v.amountOff };
  return { kind: 'Promo', ...part, reason: v.reason.trim() || (draft ? 'Promo' : '') };
}

function checks(kind, v) {
  if (!byLaw(kind)) return v.way === 'percent' ? { percentOff: checkQuantity(v.percentOff, { required: true, min: 0, max: 100, places: 2 }) || (!above(v.percentOff) && 'Type a percent above zero.') } : { amountOff: checkMoney(v.amountOff, { required: true, min: 0 }) || (!above(v.amountOff) && 'Type an amount above zero.') };
  return { usedElsewhere: v.elsewhere && checkMoney(v.usedElsewhere, { required: true, min: 0 }) };
}

function useSum({ store, ctx, staff, ticket, kind }, v) {
  const [state, setState] = useState({ lines: null, error: '' });
  const wrong = Object.values(checks(kind, v)).some(Boolean);
  const discount = toDiscount(kind, v, true);
  useEffect(() => {
    if (wrong) { setState({ lines: null, error: '' }); return undefined; }
    let on = true;
    quote(quick(store), { ...toInput({ ...ticket, discount }), approvedBy: ticket.approvedBy || anyApprover(staff) }, ctx)
      .then((q) => on && setState({ lines: q.lines, warnings: q.warnings, error: '' }), (e) => on && setState({ lines: null, error: e.message }));
    return () => { on = false; };
  }, [JSON.stringify(discount), wrong]);
  return state;
}

function CardStep(props) {
  const { store, ctx, staff, ticket, change, kind, onBack, onClose, catalog } = props;
  const law = byLaw(kind);
  const kept = ticket.discount?.kind === kind ? ticket.discount : null;
  const form = useForm({
    initial: { id: kept?.id ?? '', name: kept?.name ?? '', elsewhere: Boolean(kept?.usedElsewhere), usedElsewhere: kept?.usedElsewhere ?? '', way: kept?.amountOff ? 'amount' : 'percent', percentOff: kept?.percentOff ?? '', amountOff: kept?.amountOff ?? '', reason: kept?.reason ?? '', ...noApproval },
    check: (v) => checks(kind, v),
    submit: async (v) => {
      const who = law ? null : await approve(v, { store, ctx, staff });
      change({ discount: toDiscount(kind, v), ...(who && { approvedBy: who.approvedBy, approver: who.name }) });
      onClose();
    },
  });
  const v = form.values;
  const sums = useSum(props, v);
  const title = KINDS.find((k) => k.kind === kind).title;
  return html`<${Dialog} open title=${title} onClose=${onClose}><${Form} form=${form} submitLabel="Give the discount" onCancel=${onBack} cancelLabel="Back"><${Stack}>
    <${Stepper} steps=${['Which discount', 'ID and sum']} current=${1} onStep=${onBack} />
    ${law ? html`<${Columns} min=${200}><${TextInput} label=${`${DISCOUNT_KINDS[kind]} ID number`} required autoFocus ...${form.field('id')} /><${TextInput} label="Name on the ID" required ...${form.field('name')} /><//>` : html`<${PromoFields} ...${{ store, ctx, staff, form }} />`}
    ${law && kind !== 'Athlete' && above(catalog.settings.BasicWeeklyCap) && html`<${Checkbox} label="The booklet shows basic goods bought in other shops this week" value=${v.elsewhere} onValue=${(elsewhere) => form.set({ elsewhere })} />
      ${v.elsewhere && html`<${MoneyInput} label="Amount already used this week" required min="0" ...${form.field('usedElsewhere')} />`}`}
    ${sums.error && html`<p class="hint">${sums.error}</p>`}
    ${sums.lines && html`<${Panel} title="How it is worked out"><${Explained} lines=${sums.lines} law=${law} cap=${catalog.settings.BasicWeeklyCap} />${(sums.warnings ?? []).map((text) => html`<${Notice} key=${text} tone="info">${text}<//>`)}<//>`}
  <//><//><//>`;
}

function PromoFields({ store, ctx, staff, form }) {
  return html`<${Choice} label="Taken off as" ...${form.field('way')} options=${[{ value: 'percent', label: 'Percent' }, { value: 'amount', label: 'Amount' }]} />
    ${form.values.way === 'percent' ? html`<${QuantityInput} label="Percent off" unit="%" places=${2} max="100" required autoFocus ...${form.field('percentOff')} />` : html`<${MoneyInput} label="Amount off the whole sale" required min="0" autoFocus ...${form.field('amountOff')} />`}
    <${TextInput} label="Why?" required ...${form.field('reason')} />
    <${ApprovalFields} ...${{ store, ctx, staff, form }} />`;
}

const total = (lines, field) => sum(lines.map((l) => l[field]));
const percentOf = (rate) => `${qty(dec(rate).mul(100))}%`;

/** The sum in the words a cashier can read out. */
function Explained({ lines, law, cap }) {
  const full = lines.filter((l) => above(l.DiscountRate));
  const basic = lines.filter((l) => above(l.BasicCovered));
  const rest = lines.filter((l) => !full.includes(l) && !basic.includes(l));
  const pays = total(lines, 'LineTotal');
  const gross = total(lines, 'Gross');
  if (!law) return html`<${Sums} rows=${[['Before discount', gross], ['Discount', pays.sub(gross)], ['To pay', pays, 'total']]} />`;
  const names = (list) => list.map((l) => l.Description).join(', ');
  const lessVat = total(full, 'LessVat');
  const without = total(full, 'Gross').sub(lessVat);
  const covered = total(basic, 'BasicCovered');
  const cut = total(basic, 'OtherDiscount');
  return html`<${Stack} tight>
    ${full.length > 0 && html`<p><strong>Medicines and other goods with the full discount.</strong> ${names(full)}: ${money(total(full, 'Gross'))}. ${above(lessVat) ? `The VAT of ${money(lessVat)} comes off first, which leaves ${money(without)}. ` : ''}Then ${percentOf(full[0].DiscountRate)} of ${money(without)} comes off: ${money(total(full, 'StatutoryDiscount'))}.</p>`}
    ${basic.length > 0 && html`<p><strong>Basic goods.</strong> ${names(basic)}: ${percentOf(cut.div(covered).round(4))} of ${money(covered)} comes off: ${money(cut)}. The VAT stays in. One ID gets this on ${money(cap)} of goods a week.</p>`}
    ${rest.length > 0 && html`<p><strong>No discount by law.</strong> ${names(rest)}.</p>`}
    <${Sums} rows=${[['Before discount', gross], !lessVat.isZero() && ['VAT taken off', lessVat.neg()], ['Discount', pays.sub(gross).add(lessVat)], ['To pay', pays, 'total']]} />
    ${!below(pays.sub(gross)) && html`<p class="hint">Nothing on the sale has this discount yet. It counts for goods added later.</p>`}
  <//>`;
}
