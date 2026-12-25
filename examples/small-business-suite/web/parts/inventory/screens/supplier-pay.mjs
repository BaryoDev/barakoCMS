import { html, Checkbox, Choice, Columns, Dialog, Facts, Form, MoneyInput, Notice, Select, Stack, TextInput, checkMoney, dec, money, useForm } from '../../../shell/kit.mjs';
import { DrawerChoice, useShift } from '../../hotel/screens/drawer.mjs';
import { paySupplier } from '../commands.mjs';
import { above, runNumbered } from './common.mjs';
import { billName } from './supplier-bills.mjs';

/** Pays one bill, or whatever is owed, oldest first. The amount starts at what is owed and can be less. */
export function PaySupplier({ store, ctx, run, supplier, methods, bill, onClose }) {
  const drawer = useShift(store, ctx);
  const { shift } = drawer;
  const owed = dec(bill ? bill.balance : above(supplier.owed) ? supplier.owed : 0);
  const usable = methods.filter((m) => !m.Inactive && !['OnCredit', 'FromDeposit'].includes(m.Kind)).sort((a, b) => (a.Sort ?? 99) - (b.Sort ?? 99));
  const methodOf = (v) => usable.find((m) => m.id === v.method);
  const more = (v) => !checkMoney(v.amount) && dec(v.amount || 0).cmp(owed) > 0;
  const form = useForm({
    initial: { method: '', amount: owed.isZero() ? '' : owed.toFixed(2), reference: '', bank: '', chequeNumber: '', drawer: false, ahead: false, note: '' },
    check: (v) => ({
      method: !v.method && 'Choose how it is paid.', amount: !checkMoney(v.amount) && !above(v.amount) && 'Type an amount above zero.', ahead: more(v) && !v.ahead && 'Tick this, or lower the amount.',
      reference: methodOf(v)?.NeedsReference && methodOf(v).Kind !== 'Cheque' && !v.reference.trim() && 'Type the reference number.', chequeNumber: methodOf(v)?.Kind === 'Cheque' && !v.chequeNumber.trim() && 'Type the cheque number.',
    }),
    submit: async (v) => {
      const text = (x) => x.trim() || undefined;
      const { Kind } = methodOf(v);
      await runNumbered({ run, store }, paySupplier, {
        supplier: supplier.id, method: v.method, amount: v.amount, [bill?.isCost ? 'cost' : 'receipt']: bill?.id, reference: Kind === 'Cash' || Kind === 'Cheque' ? undefined : text(v.reference), bank: Kind === 'Cheque' ? text(v.bank) : undefined, chequeNumber: Kind === 'Cheque' ? text(v.chequeNumber) : undefined,
        fromDrawer: Kind === 'Cash' && v.drawer, advance: more(v) && v.ahead, note: text(v.note),
      }, (number, r) => ({
        title: `${money(v.amount, { currency: true })} paid to ${supplier.Name}${number && `, ${number}`}`, detail: `${above(r.result.balance) ? `${money(r.result.balance, { currency: true })} is left to pay${bill ? ' on this bill' : ''}.` : 'Nothing is left to pay on it.'} A supervisor or the owner can void a mistake today, under Payments.`,
      }));
      onClose();
    },
  });
  const v = form.values;
  const kind = methodOf(v)?.Kind;
  const list = usable.map((m) => ({ value: m.id, label: m.Name }));
  return html`<${Dialog} open title=${bill ? `Pay ${bill.number || bill.what ? `bill ${billName(bill)}` : 'the new bill'}` : `Pay ${supplier.Name}`} onClose=${onClose}><${Form} form=${form} big hotkey="F9" submitLabel="Save the payment" onCancel=${onClose}><${Stack}>
    <${Facts} items=${[['Supplier', supplier.Name], bill?.invoice && ['Their number', bill.invoice], ['Left to pay', money(owed, { currency: true })]]} />
    ${!bill && owed.isZero() && html`<${Notice} tone="info" title="Nothing is owed now">What you pay is kept as paid ahead, for the next delivery.<//>`}
    ${!bill && supplier.bills.length > 1 && html`<p class="hint">It goes to the oldest bills first. To pay one bill, press Pay this next to it.</p>`}
    ${list.length <= 6 ? html`<${Choice} label="Paid by" required options=${list} ...${form.field('method')} />` : html`<${Select} label="Paid by" required options=${list} ...${form.field('method')} />`}
    <${MoneyInput} label="Amount" big required min="0" ...${form.field('amount')} />
    ${more(v) && html`<${Checkbox} label="Pay ahead" hint=${`This is ${money(dec(v.amount).sub(owed), { currency: true })} more than is owed. It stays with the supplier for the next bill.`} ...${form.field('ahead')} />`}
    ${kind === 'Cash' && shift && html`<${Checkbox} label="Taken from the drawer" hint="Then the shift expects that much less cash." ...${form.field('drawer')} />`}
    ${kind === 'Cash' && v.drawer && html`<${DrawerChoice} drawer=${drawer} label="From which drawer?" />`}
    ${kind === 'Cheque' && html`<${Columns} min=${170}><${TextInput} label="Bank" ...${form.field('bank')} /><${TextInput} label="Cheque number" required ...${form.field('chequeNumber')} /><//>`}
    ${kind && !['Cash', 'Cheque'].includes(kind) && html`<${TextInput} label="Reference number" required=${Boolean(methodOf(v).NeedsReference)} ...${form.field('reference')} />`}
    <${TextInput} label="Note" ...${form.field('note')} />
  <//><//><//>`;
}
