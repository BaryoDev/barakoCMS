// The rates in force on a day. A line copies them, so a later change never touches an old bill.
import { dayText, fail, listAll } from './common.mjs';

export async function taxTable(store) {
  const settings = (await listAll(store, 'taxSetting')).sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1));
  return {
    on(day) {
      return settings.find((s) => s.EffectiveFrom <= day) ?? fail(`No tax and discount rates are set for ${dayText(day)}. Add them in Settings first.`);
    },
  };
}

export const taxFields = (setting) => ({
  TaxSetting: setting.id,
  PriceIncludesVat: Boolean(setting.PricesIncludeVat),
  VatRate: setting.VatRegistered ? setting.VatRate : 0,
  ServiceRate: setting.ServiceRate,
});
