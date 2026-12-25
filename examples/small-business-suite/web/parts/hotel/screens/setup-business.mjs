import { html, Screen, Panel, Stack, Columns, Checkbox, Choice, Form, Loading, Notice, TextInput, MoneyInput, QuantityInput, useForm, useLoad, useToast, dec, qty } from '../../../shell/kit.mjs';
import { above } from './common.mjs';
import { saveEntry } from './setup-list.mjs';

const share = (percent) => (percent === '' ? undefined : dec(percent).div(100).toNumber());
const percent = (part) => (part === undefined || part === null ? '' : qty(dec(part).mul(100)));
const number = (text) => (text === '' ? undefined : dec(text).toNumber());
const shown = (value) => String(value ?? '');

/** Only what the parts of this business use is asked for. A business that does not say which parts it has uses all of them. */
const partsOf = (ctx) => { const uses = (part) => ctx.tenant?.parts?.includes(part) ?? true; return { hotel: uses('hotel'), till: uses('pos') }; };

export function SetupBusiness({ store, ctx }) {
  const read = useLoad(async () => {
    const [[business], [shop]] = await Promise.all(['business', 'shopSetting'].map((type) => (store.definition(type) ? store.list(type) : [])));
    return { business: business ?? null, shop: shop ?? null, hasShop: Boolean(store.definition('shopSetting')) };
  }, [store]);
  return html`<${Screen} title="Business" sub="These details go on every print."><${Loading} of=${read}>${() => html`<${BusinessForm} key=${read.value.business?.id ?? 'new'} ...${{ store, ctx, ...read.value }} />`}<//><//>`;
}

const BUSINESS = ['Name', 'Address', 'Phone', 'TaxId', 'PrintFooter', 'HouseRules', 'CheckInTime', 'CheckOutTime', 'LateUntil', 'EventTerms'];
const shopForm = (shop = {}) => ({
  basicRate: percent(shop.BasicRate), basicCap: shown(shop.BasicWeeklyCap), basicKinds: shown(shop.BasicKinds), basicBy: shop.ConfirmedBy ?? '',
  creditDays: shown(shop.CreditDays), overCredit: shop.OverCredit ?? 'Refuse', unsaved: shop.UnsavedNeedsApproval !== false,
});
const shopData = (v) => ({
  BasicRate: share(v.basicRate), BasicWeeklyCap: number(v.basicCap), BasicKinds: number(v.basicKinds), ConfirmedBy: v.basicBy.trim(), CreditDays: number(v.creditDays), OverCredit: v.overCredit, UnsavedNeedsApproval: v.unsaved,
});
const BOTH = 'Fill in both the discount and the weekly limit, or neither.';
export const checkBusiness = (v) => ({
  basicRate: above(v.basicCap) && !above(v.basicRate) && BOTH,
  basicCap: above(v.basicRate) && !above(v.basicCap) && BOTH,
});

function BusinessForm({ store, ctx, business, shop, hasShop }) {
  const toast = useToast();
  const has = partsOf(ctx);
  const old = business?.data ?? { Kind: 'Hotel' };
  const shopBefore = shopForm(shop?.data);
  const form = useForm({
    after: 'keep', check: checkBusiness,
    initial: { ...Object.fromEntries(BUSINESS.map((name) => [name, old[name] ?? ''])), late: percent(old.LateRate), voucher: shown(old.VoucherLimit), ...shopBefore },
    submit: async (v) => {
      if (hasShop && Object.keys(shopBefore).some((name) => v[name] !== shopBefore[name])) await saveEntry(store, ctx, 'shopSetting', shop, shopData(v));
      await saveEntry(store, ctx, 'business', business, { ...Object.fromEntries(BUSINESS.map((name) => [name, v[name].trim()])), Kind: old.Kind, LateRate: share(v.late), VoucherLimit: number(v.voucher) });
      toast.good({ title: 'Business details saved', detail: 'New prints use them from now on.' });
    },
  });
  return html`<${Form} form=${form} submitLabel="Save the details"><${Stack}>
    <${Panel} title="Name and address"><${Columns} min=${240}><${TextInput} label="Name" required ...${form.field('Name')} /><${TextInput} label="Phone" type="tel" ...${form.field('Phone')} /><${TextInput} label="Tax number (TIN)" ...${form.field('TaxId')} /><//>
      <${TextInput} label="Address" multiline ...${form.field('Address')} /><//>
    ${has.hotel && html`<${Panel} title="Check-in and check-out"><${Columns} min=${200}>
      <${TextInput} label="Check-in time" type="time" ...${form.field('CheckInTime')} /><${TextInput} label="Check-out time" type="time" ...${form.field('CheckOutTime')} />
      <${QuantityInput} label="Late check-out costs" unit="% of a night" places=${2} max="100" ...${form.field('late')} /><${TextInput} label="After this time, a full night" type="time" ...${form.field('LateUntil')} /><//><//>`}
    <${Panel} title="Cash paid out"><${Columns} min=${240}><${MoneyInput} label="A clerk may pay out in a day" hint="By voucher, without the owner or a supervisor. All vouchers of the day count together. Empty means PHP 1,000.00, and 0 means always ask." ...${form.field('voucher')} /><//><//>
    ${hasShop && (has.till || has.hotel) && html`<${PayLater} form=${form} ...${has} />`}
    ${hasShop && has.till && html`<${TillRules} form=${form} /><${BasicGoods} form=${form} />`}
    <${Panel} title="On paper"><${TextInput} label=${has.hotel || has.till ? 'Words at the foot of a bill' : 'Words at the foot of a print'} ...${form.field('PrintFooter')} />
      ${has.hotel && html`<${TextInput} label="House rules, on the registration card" multiline ...${form.field('HouseRules')} />
      <${TextInput} label="Terms for events, on the event contract" multiline placeholder="When the deposit is due, what happens when the event is cancelled" ...${form.field('EventTerms')} />`}<//>
  <//><//>`;
}

const EMPTY_DAYS = { hotel: 'Empty means 30 days after the stay.', till: 'Empty means the day of the sale.', both: 'Empty means 30 days for a stay, and the same day for a sale at the till.' };
const PayLater = ({ form, till, hotel }) => html`<${Panel} title="Customers who pay later"><${Stack}>
  <${Columns} min=${240}><${QuantityInput} label="Usual days to pay" unit="days" places=${0} hint=${`For a customer who has no days of their own in Setup, Customers. ${EMPTY_DAYS[till && hotel ? 'both' : till ? 'till' : 'hotel']}`} ...${form.field('creditDays')} /><//>
  ${till && html`<${Choice} label="A sale above the limit of the customer" options=${[{ value: 'Refuse', label: 'Is refused' }, { value: 'Approve', label: 'Needs a supervisor' }]} ...${form.field('overCredit')} />`}
<//><//>`;

const TillRules = ({ form }) => html`<${Panel} title="At the till"><${Checkbox} label="Taking goods off a sale that is not saved yet needs a supervisor"
  hint="When this is off, the cashier gives only the reason. It is still listed in Reports, Activity, with the name, the goods and the amount." ...${form.field('unsaved')} /><//>`;

/** The law sets these and changes them, so the page says whom to ask and never shows an amount as if it were certain. */
const BasicGoods = ({ form }) => html`<${Panel} title="Basic goods for seniors and PWDs"><${Stack}>
  ${above(form.values.basicRate) && !form.values.basicBy.trim() && html`<${Notice} tone="wait" title="Nobody has confirmed these amounts">The government sets the discount and the weekly limit, and changes them. Ask your accountant or the DTI (Department of Trade and Industry) for the ones in force. Then write who confirmed them.<//>`}
  <${Columns} min=${220}><${QuantityInput} label="Discount on basic goods" unit="%" places=${2} max="100" ...${form.field('basicRate')} />
    <${MoneyInput} label="Weekly limit of one customer" ...${form.field('basicCap')} />
    <${QuantityInput} label="Kinds of goods to use all of it" places=${0} ...${form.field('basicKinds')} />
    <${TextInput} label="Confirmed by" hint="Who told you these amounts, and when." ...${form.field('basicBy')} /><//>
  <p class="hint">The limit is the price of the goods in one week, not the discount. It counts from the next sale. Sales already saved stay as they are. Which items are basic goods is set in Items. Empty means no such discount.</p>
<//><//>`;
