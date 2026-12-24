// The rates that count on a day, and that nobody can use the ones from before.
import test from 'node:test';
import assert from 'node:assert/strict';
import { rateOf, saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { addDays } from '../web/shell/dates.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { DAY, PEOPLE, openShop } from './pos-helper.mjs';

const newRates = { VatRegistered: true, VatRate: 0.1, PricesIncludeVat: true, SeniorRate: 0.3, PwdRate: 0.3, ServiceRate: 0, RoomShare: 'OwnShare' };
const chain = async (store) => (await store.list('taxSetting')).map(({ data }) => [data.EffectiveFrom, data.ReplacedOn ?? null]).sort();

async function shopWithRates() {
  const shop = await openShop({ goods: { soap: { price: 110, cost: 60, opening: 20 }, syrup: { price: 112, cost: 60, opening: 20, medicine: true } } });
  shop.store.user = PEOPLE.owner;
  const [first] = await shop.store.list('taxSetting');
  return { shop, first };
}

test('A setting ends on the day the next one starts, in whatever order they are entered', async () => {
  const { shop: { store }, first } = await shopWithRates();
  const start = first.data.EffectiveFrom;
  const day = (n) => addDays(DAY, n);
  await saveTaxRates(store, { data: { ...newRates, EffectiveFrom: day(20) } });
  const between = await saveTaxRates(store, { data: { ...newRates, EffectiveFrom: day(10) } });
  assert.deepEqual(await chain(store), [[start, day(10)], [day(10), day(20)], [day(20), null]]);
  await saveTaxRates(store, { entry: await store.get(between), data: { EffectiveFrom: day(30) } });
  assert.deepEqual(await chain(store), [[start, day(20)], [day(20), day(30)], [day(30), null]]);
  await saveTaxRates(store, { entry: await store.get(between), data: { EffectiveFrom: day(5) } });
  assert.deepEqual(await chain(store), [[start, day(5)], [day(5), day(20)], [day(20), null]]);
  const settings = (await store.list('taxSetting')).map(({ id, data }) => ({ id, ...data }));
  assert.deepEqual([rateOf(settings, day(4)).id, rateOf(settings, day(5)).id, rateOf(settings, day(19)).id, rateOf(settings, '2000-01-01')], [first.id, between, between, null]);
});

test('New rates cannot stand beside rates that have no end, and rates that end are not opened again beside them', async () => {
  const { shop: { store }, first } = await shopWithRates();
  const add = (data) => store.batch([{ op: 'create', contentType: 'taxSetting', id: crypto.randomUUID(), data: { ...newRates, ...data } }], { key: crypto.randomUUID() });
  await assert.rejects(add({ EffectiveFrom: DAY }), /no end yet/);
  await assert.rejects(add({ EffectiveFrom: DAY, ReplacedOn: DAY }), /after they start/);
  await saveTaxRates(store, { data: { ...newRates, EffectiveFrom: DAY } });
  const old = await store.get(first.id);
  const { Ended, ReplacedOn, ...open } = old.data;
  assert.equal(ReplacedOn, DAY);
  await assert.rejects(store.update(first.id, open), /no end yet/);
  await store.update(first.id, { ...old.data, ConfirmedBy: 'The accountant' });
});

test('When new rates are refused, the ones before keep going', async () => {
  const { shop: { store }, first } = await shopWithRates();
  await assert.rejects(saveTaxRates(store, { data: { ...newRates, EffectiveFrom: DAY, RoomShare: 'Nobody' } }));
  assert.deepEqual(await chain(store), [[first.data.EffectiveFrom, null]]);
});

test('A line with the rates from before is refused once new ones count, and the till uses the new ones', async () => {
  const { shop, first } = await shopWithRates();
  const old = await till.sell(shop.store, { lines: [shop.line('soap', 1)], payments: shop.cash() }, { ...shop.ctx(), user: PEOPLE.cashier });
  await saveTaxRates(shop.store, { data: { ...newRates, EffectiveFrom: DAY } });
  shop.store.user = PEOPLE.cashier;
  assert.equal(old.steps.find((step) => step.contentType === 'saleLine').data.TaxSetting, first.id);
  await assert.rejects(shop.store.batch(old.steps, { key: crypto.randomUUID() }), /not those in force/);
  const nobody = old.steps.map((step) => (step.contentType === 'saleLine' ? { ...step, data: { ...step.data, TaxSetting: null } } : step));
  await assert.rejects(shop.store.batch(nobody, { key: crypto.randomUUID() }), /not those in force/);
  const sold = await shop.sell([shop.line('soap', 1)]);
  const [line] = await shop.rows('saleLine', { Sale: sold.id });
  assert.deepEqual([line.VatRate, line.VatAmount], [0.1, 10]);
  const senior = await shop.sell([shop.line('syrup', 1)], { discount: { kind: 'Senior', id: 'OSCA-1', name: 'Ana Reyes' } });
  assert.equal((await shop.rows('saleLine', { Sale: senior.id }))[0].DiscountRate, 0.3);
});
