import { html, Columns, Select, showDate } from '../../shell/kit.mjs';
import { DISCOUNT_KINDS } from '../hotel/screens/common.mjs';
import { ReportScreen } from '../hotel/screens/report-kit.mjs';
import { allDiscounts } from './discount-register.mjs';

const added = (key, title) => ({ key, title, type: 'money', total: true });
const nameOf = (kind) => DISCOUNT_KINDS[kind] ?? kind;
const entries = (count) => `${count} ${count === 1 ? 'entry' : 'entries'}`;

const openLabel = (parts) => (parts && !parts.includes('pos') ? 'Open the bill of' : parts && !parts.includes('hotel') ? 'Open the sale of' : 'Open the bill or sale of');

/** Text that may take more than one line, so that the amounts stay in the window. `says` is what the screen shows, where that is more than the value. */
const narrow = (column, says = (r) => column.value?.(r) ?? r[column.key]) => ({ ...column, render: (r) => html`<span style=${{ whiteSpace: 'normal' }}>${says(r)}</span>` });
const holder = (r) => (r.names && r.names !== r.guest ? `${r.ids}, ${r.names}` : r.ids);

const columnsOf = (v) => [
  narrow({ key: 'guest', title: 'Customer' }), narrow({ key: 'date', title: 'Day', type: 'date' }, (r) => [showDate(r.date, 'short'), r.number].filter(Boolean).join(', ')), { key: 'number', title: 'Bill or sale', onlyFile: true },
  narrow({ key: 'kind', title: 'Kind', value: (r) => nameOf(r.kind) }, (r) => [nameOf(r.kind), r.approvedBy && `Approved by ${r.approvedBy}`].filter(Boolean).join('. ')), narrow({ key: 'ids', title: 'ID number' }, holder),
  { key: 'names', title: 'Name on the ID', wrap: true, onlyFile: true }, narrow({ key: 'description', title: 'What' }), { key: 'approvedBy', title: 'Approved by', onlyFile: true },
  added('gross', 'Price'), ...(v.saysVat ? [added('lessVat', 'VAT off')] : []), added('discount', 'Discount'), added('total', 'Amount'),
];

/** Two facts in one column keep the numbers whole and the letters large enough to read. */
const paperOf = (v) => [
  { key: 'guest', title: 'Customer and bill', value: (r) => [r.guest, r.number].filter(Boolean).join(', '), paperWidth: 2.5 }, { key: 'date', title: 'Day', type: 'date' },
  { key: 'kind', title: 'Kind', value: (r) => [nameOf(r.kind), r.approvedBy && `Approved by ${r.approvedBy}`].filter(Boolean).join('. '), paperWidth: 1.5 }, { key: 'ids', title: 'ID number and name', value: (r) => [r.ids, r.names].filter(Boolean).join(', '), paperWidth: 2 },
  ...columnsOf(v).filter((c) => c.type === 'money')];

const Kinds = ({ chosen, value, set }) => (value?.totals.length > 1 || chosen.kind) && html`<${Columns} min=${220}><${Select} label="Show" value=${chosen.kind ?? ''} onValue=${(kind) => set({ kind })}
  options=${[{ value: '', label: 'All discounts' }, ...(value?.totals ?? []).map(({ kind }) => ({ value: kind, label: nameOf(kind) }))]} /><//>`;

export const DiscountReport = ({ store, ctx, navigate }) => html`<${ReportScreen} ...${{ store, ctx }} title="Discount register" name="discount-register" load=${allDiscounts}
  intro="Senior, PWD and every other discount given, with the ID number and name it was given for." filters=${Kinds} rows=${(v, { kind }) => v.rows.filter((r) => !kind || r.kind === kind)}
  figures=${(v) => v.totals.map((t) => ({ label: nameOf(t.kind), value: t.discount, type: 'money', note: entries(t.count) }))}
  onOpen=${(r) => (r.sale ? navigate('pos-sale', { id: r.sale }) : r.booking && navigate('hotel-bill', { id: r.booking }))} openLabel=${openLabel(ctx.tenant?.parts)}
  paper=${paperOf} columns=${columnsOf} />`;
