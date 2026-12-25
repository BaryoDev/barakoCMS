// The rates in force on a day. A line copies them, so a later change never touches an old bill.
import { rateOf } from '../../shared/tax-rates.mjs';
import { dayText, fail, listAll } from './common.mjs';

export async function taxTable(store) {
  const settings = await listAll(store, 'taxSetting');
  return {
    of: (id) => settings.find((setting) => setting.id === id),
    on(day) {
      return rateOf(settings, day) ?? fail(`No tax and discount rates are set for ${dayText(day)}. Add them in Setup, Tax and discounts.`);
    },
  };
}

export const taxFields = (setting) => ({
  TaxSetting: setting.id,
  PriceIncludesVat: Boolean(setting.PricesIncludeVat),
  VatRate: setting.VatRegistered ? setting.VatRate : 0,
  ServiceRate: setting.ServiceRate,
});
