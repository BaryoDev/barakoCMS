import { html, Screen, Panel, Stack, Columns, Form, Loading, Notice, TextInput, MoneyInput, QuantityInput, Checkbox, Select, Choice, DateInput, StatusTag, useForm, useLoad, useToast, dec, qty, showDate, addDays } from '../../../shell/kit.mjs';
import { METHOD_KINDS, options } from './common.mjs';
import { SetupList, saveEntry } from './setup-list.mjs';
import { inForce, saveTaxRates } from '../../shared/tax-rates.mjs';

const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();
const share = (percent) => dec(percent || 0).div(100).toNumber();
const percent = (part) => qty(dec(part ?? 0).mul(100));

const methods = {
  type: 'payMethod', title: 'Ways to pay', one: 'a way to pay', intro: 'What the desk and the till can choose when money is taken.', sort: 'Sort',
  columns: () => [{ key: 'Name', title: 'Name' }, { key: 'Kind', title: 'Counts as', value: (r) => METHOD_KINDS[r.Kind] }, { key: 'NeedsReference', title: 'Asks for a reference', value: (r) => (r.NeedsReference ? 'Yes' : 'No') }, { key: 'Sort', title: 'Order', type: 'number' }],
  toForm: (r) => ({ Name: r?.Name ?? '', Kind: r?.Kind ?? 'Cash', NeedsReference: Boolean(r?.NeedsReference), Sort: String(r?.Sort ?? '') }),
  toData: (v) => ({ Name: v.Name.trim(), Kind: v.Kind, NeedsReference: v.NeedsReference, Sort: v.Sort === '' ? undefined : Number(v.Sort) }),
  check: (v, { all }) => ({ Name: all.some((r) => same(r.Name, v.Name)) && 'Another way to pay has this name.' }),
  fields: (form) => html`<${Columns} min=${200}><${TextInput} label="Name" required ...${form.field('Name')} /><${Select} label="Counts as" required options=${options(METHOD_KINDS).filter((kind) => kind.value !== 'ToRoom')} ...${form.field('Kind')} />
    <${QuantityInput} label="Order in lists" places=${0} ...${form.field('Sort')} /><//><${Checkbox} label="Ask for a reference number" ...${form.field('NeedsReference')} />
    <p class="hint">Payments already taken keep the kind they had.</p>`,
};
export const SetupPayMethods = (props) => html`<${SetupList} ...${props} ...${methods} />`;

export function SetupBusiness({ store, ctx }) {
  const read = useLoad(async () => ({ entry: (await store.list('business'))[0] ?? null }), [store]);
  return html`<${Screen} title="Business" sub="These details go on every print."><${Loading} of=${read}>${() => html`<${BusinessForm} key=${read.value.entry?.id ?? 'new'} store=${store} ctx=${ctx} entry=${read.value.entry} />`}<//><//>`;
}

const BUSINESS = ['Name', 'Address', 'Phone', 'TaxId', 'PrintFooter', 'HouseRules', 'CheckInTime', 'CheckOutTime', 'LateUntil', 'EventTerms'];

function BusinessForm({ store, ctx, entry }) {
  const toast = useToast();
  const old = entry?.data ?? { Kind: 'Hotel' };
  const form = useForm({
    after: 'keep', initial: { ...Object.fromEntries(BUSINESS.map((name) => [name, old[name] ?? ''])), late: old.LateRate === undefined || old.LateRate === null ? '' : percent(old.LateRate), voucher: String(old.VoucherLimit ?? '') },
    submit: async (v) => {
      await saveEntry(store, ctx, 'business', entry, { ...Object.fromEntries(BUSINESS.map((name) => [name, v[name].trim()])), Kind: old.Kind, LateRate: v.late === '' ? undefined : share(v.late), VoucherLimit: v.voucher === '' ? undefined : dec(v.voucher).toNumber() });
      toast.good({ title: 'Business details saved', detail: 'New prints use them from now on.' });
    },
  });
  return html`<${Form} form=${form} submitLabel="Save the details"><${Stack}>
    <${Panel} title="Name and address"><${Columns} min=${240}><${TextInput} label="Name" required ...${form.field('Name')} /><${TextInput} label="Phone" type="tel" ...${form.field('Phone')} /><${TextInput} label="Tax number (TIN)" ...${form.field('TaxId')} /><//>
      <${TextInput} label="Address" multiline ...${form.field('Address')} /><//>
    <${Panel} title="Check-in and check-out"><${Columns} min=${200}>
      <${TextInput} label="Check-in time" type="time" ...${form.field('CheckInTime')} /><${TextInput} label="Check-out time" type="time" ...${form.field('CheckOutTime')} />
      <${QuantityInput} label="Late check-out costs" unit="% of a night" places=${2} max="100" ...${form.field('late')} /><${TextInput} label="After this time, a full night" type="time" ...${form.field('LateUntil')} /><//><//>
    <${Panel} title="Cash paid out"><${Columns} min=${240}><${MoneyInput} label="A clerk may pay out in a day" hint="By voucher, without the owner or a supervisor. All vouchers of the day count together. Empty means PHP 1,000.00, and 0 means always ask." ...${form.field('voucher')} /><//><//>
    <${Panel} title="On paper"><${TextInput} label="Words at the foot of a bill" ...${form.field('PrintFooter')} /><${TextInput} label="House rules, on the registration card" multiline ...${form.field('HouseRules')} />
      <${TextInput} label="Terms for events, on the event contract" multiline placeholder="When the deposit is due, what happens when the event is cancelled"  ...${form.field('EventTerms')} /><//>
  <//><//>`;
}

const taxData = (v) => ({ EffectiveFrom: v.EffectiveFrom, VatRegistered: v.VatRegistered === 'yes', VatRate: share(v.VatRate), PricesIncludeVat: v.PricesIncludeVat === 'yes', SeniorRate: share(v.SeniorRate), PwdRate: share(v.PwdRate), ServiceRate: share(v.ServiceRate), RoomShare: v.RoomShare, ConfirmedBy: v.ConfirmedBy.trim() });

export function SetupTax({ store, ctx }) {
  const read = useLoad(async () => (await store.list('taxSetting')).sort((a, b) => (a.data.EffectiveFrom < b.data.EffectiveFrom ? 1 : -1)), [store]);
  const rows = read.value ?? [];
  const now = rows.find((r) => inForce(r.data, ctx.businessDate));
  return html`<${SetupList} ...${{ store, ctx }} type="taxSetting" title="Tax and discounts" one="rates" sort="-EffectiveFrom" intro="Rates change from a day on. Bills made before that day keep the rates they had."
    note=${() => read.value && html`<${Confirmed} now=${now?.data} />`}
    columns=${() => [
      { key: 'EffectiveFrom', title: 'From', type: 'date' }, { key: 'ReplacedOn', title: 'Replaced from', type: 'date' }, { key: 'VatRegistered', title: 'VAT registered', value: (r) => (r.VatRegistered ? 'Yes' : 'No') }, { key: 'VatRate', title: 'VAT', value: (r) => `${percent(r.VatRate)}%` },
      { key: 'SeniorRate', title: 'Senior', value: (r) => `${percent(r.SeniorRate)}%` }, { key: 'PwdRate', title: 'PWD', value: (r) => `${percent(r.PwdRate)}%` }, { key: 'ServiceRate', title: 'Service charge', value: (r) => `${percent(r.ServiceRate)}%` },
      { key: 'RoomShare', title: 'Shared room', value: (r) => (r.RoomShare === 'WholeRoom' ? 'Whole room' : 'Own share') },
      { key: 'ConfirmedBy', title: 'Confirmed by', value: (r) => r.ConfirmedBy ?? '', render: (r) => r.ConfirmedBy || html`<${StatusTag} tone="wait">Not confirmed<//>` }]}
    toForm=${(r) => { const d = r ?? now?.data ?? {}; return {
      EffectiveFrom: r?.EffectiveFrom ?? addDays(ctx.businessDate, 1), VatRegistered: d.VatRegistered === false ? 'no' : 'yes', VatRate: percent(d.VatRate ?? 0.12), PricesIncludeVat: d.PricesIncludeVat === false ? 'no' : 'yes',
      SeniorRate: percent(d.SeniorRate ?? 0.2), PwdRate: percent(d.PwdRate ?? 0.2), ServiceRate: percent(d.ServiceRate ?? 0), RoomShare: d.RoomShare ?? 'OwnShare', ConfirmedBy: r?.ConfirmedBy ?? '', old: Boolean(r) }; }}
    save=${({ entry, values }) => saveTaxRates(store, { entry, data: taxData(values) })}
    check=${(v, { all }) => ({ EffectiveFrom: all.some((r) => r.EffectiveFrom === v.EffectiveFrom) && 'Rates from this day are already in the list. Open them instead.' })}
    fields=${(form) => html`<${TaxFields} form=${form} started=${form.values.old && form.values.EffectiveFrom <= ctx.businessDate} />`} />`;
}

const Confirmed = ({ now }) => (!now ? html`<${Notice} tone="bad" title="No rates are set for today">Nothing can be charged before rates are set. Add them now.<//>`
  : now.ConfirmedBy ? html`<${Notice} tone="good" title=${`Confirmed by ${now.ConfirmedBy}`}>These are the rates from ${showDate(now.EffectiveFrom)}.<//>`
    : html`<${Notice} tone="wait" title="An accountant has not confirmed these rates">Show this page to your accountant before you rely on it. Ask above all how a room shared by a senior and others is discounted. Then open the rates and write the accountant's name.<//>`);

/** Rates that already count may only be confirmed: bills have copied them. */
function TaxFields({ form, started }) {
  const yesNo = [{ value: 'yes', label: 'Yes' }, { value: 'no', label: 'No' }];
  const off = { disabled: started };
  return html`
    ${started && html`<${Notice} tone="info" title="These rates already count">Only the accountant's name can be filled in here. For other rates, add a new row from a later day.<//>`}
    <${DateInput} label="From" required ...${form.field('EffectiveFrom')} ...${off} />
    <${Columns} min=${220}><${Choice} label="Registered for VAT?" options=${yesNo} ...${form.field('VatRegistered')} ...${off} /><${Choice} label="Do your prices include VAT?" options=${yesNo} ...${form.field('PricesIncludeVat')} ...${off} /><//>
    <${Columns} min=${200}>${[['VatRate', 'VAT'], ['SeniorRate', 'Senior discount'], ['PwdRate', 'PWD discount'], ['ServiceRate', 'Service charge']].map(([name, label]) => html`<${QuantityInput} key=${name} label=${label} unit="%" places=${2} max="100" required ...${form.field(name)} ...${off} />`)}<//>
    <${Choice} label="When a senior shares a room with others, the discount is on" ...${form.field('RoomShare')} ...${off} options=${[{ value: 'OwnShare', label: 'Their share of the room' }, { value: 'WholeRoom', label: 'The whole room' }]} />
    <${TextInput} label="Confirmed by" hint="The accountant's name. Leave it empty until they agree." ...${form.field('ConfirmedBy')} />`;
}
