import { html, dec } from '../../../shell/kit.mjs';
import { discountRegister, salesByKind, voidRegister } from '../reports.mjs';
import { CHARGE_KINDS, DISCOUNT_KINDS, numberColumn } from './common.mjs';
import { ReportScreen } from './report-kit.mjs';

const added = (key, title) => ({ key, title, type: 'money', total: true });
const toBill = (navigate) => ({ onOpen: (r) => r.booking && navigate('hotel-bill', { id: r.booking }), openLabel: 'Open the bill of' });

export const KindReport = ({ store, ctx }) => html`<${ReportScreen} ...${{ store, ctx }} title="Sales by kind" name="sales-by-kind" load=${salesByKind} intro="Every charge dated on these days, paid or not."
  figures=${(v) => [{ label: 'Total charges', value: v.totals.total, type: 'money' }, v.saysVat && { label: 'VAT', value: v.totals.vat, type: 'money' }, { label: 'Senior and PWD discount', value: v.totals.statutoryDiscount, type: 'money' }, { label: 'Other discount', value: v.totals.otherDiscount, type: 'money' }, v.fromTill !== 0 && { label: 'On bills from the till', value: v.fromTill, type: 'money', note: 'Counted in the till reports' }].filter(Boolean)}
  rows=${(v) => v.rows.map((r) => ({ ...r, id: r.kind }))} paper=${['kind', 'count', 'gross', 'less', 'vatable', 'vat', 'exempt', 'outsideVat', 'total']} columns=${(v) => [
    { key: 'kind', title: 'Charge', value: (r) => CHARGE_KINDS[r.kind] ?? r.kind }, { key: 'count', title: 'Entries', type: 'number', total: true }, added('gross', 'Price'),
    { ...added('less', 'Less'), value: (r) => dec(r.lessVat).add(dec(r.statutoryDiscount)).add(dec(r.otherDiscount)).neg() }, ...(v.saysVat ? [added('vatable', 'Sales with VAT'), added('vat', 'VAT'), added('exempt', 'Free of VAT')] : []), ...(v.saysVat && v.totals.outsideVat !== 0 ? [added('outsideVat', 'Outside VAT')] : []), added('serviceCharge', 'Service charge'), added('total', 'Amount')]} />`;

export const DiscountReport = ({ store, ctx, navigate }) => html`<${ReportScreen} ...${{ store, ctx }} title="Discount register" name="discount-register" load=${discountRegister} intro="Every discount given, with the ID number and name it was given for."
  figures=${(v) => v.totals.map((t) => ({ label: DISCOUNT_KINDS[t.kind] ?? t.kind, value: t.discount, type: 'money', note: `${t.count} ${t.count === 1 ? 'entry' : 'entries'}` }))} ...${toBill(navigate)}
  paper=${['guest', 'date', 'kind', 'ids', 'names', 'gross', 'lessVat', 'discount', 'total']} columns=${(v) => [
    { key: 'guest', title: 'Guest' }, { key: 'date', title: 'Day', type: 'date' }, { key: 'kind', title: 'Discount', value: (r) => DISCOUNT_KINDS[r.kind] ?? r.kind }, { key: 'ids', title: 'ID number' }, { key: 'names', title: 'Name on the ID', wrap: true },
    { key: 'approvedBy', title: 'Approved by' }, added('gross', 'Price'), ...(v.saysVat ? [added('lessVat', 'VAT taken off')] : []), added('discount', 'Discount'), added('total', 'Amount')]} />`;

export const VoidReport = ({ store, ctx, navigate }) => html`<${ReportScreen} ...${{ store, ctx }} title="Voids" name="void-register" load=${voidRegister} intro="Charges and payments that were taken off a bill, and why."
  figures=${(v) => [{ label: 'Taken off', value: v.totals.amount, type: 'money' }, { label: 'Entries', value: v.totals.count }]} ...${toBill(navigate)} columns=${() => [
    { key: 'guest', title: 'Guest' }, numberColumn('Bill', 'number'), { key: 'date', title: 'Day', type: 'date' }, { key: 'what', title: 'What', value: (r) => `${r.what}, ${r.how.toLowerCase()}` }, { key: 'description', title: 'Description', wrap: true }, { key: 'reason', title: 'Why', wrap: true }, added('amount', 'Amount')]} />`;
