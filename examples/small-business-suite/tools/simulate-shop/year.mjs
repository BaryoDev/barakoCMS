// The days of the shop one after another: what is done on each, by whom, and what is compared.
import { saveTaxRates } from '../../web/parts/shared/tax-rates.mjs';
import { Checks } from './checks.mjs';
import { lastDayOf, monthOf, plus, weekday } from './numbers.mjs';
import * as office from './office.mjs';
import { CASHIERS } from './shop.mjs';
import * as stockroom from './stockroom.mjs';
import * as till from './till.mjs';

const [MORNING, EVENING, LATE] = CASHIERS;
const HOURS = 10;

export class Year {
  constructor(shop) {
    this.shop = shop;
    this.checks = new Checks(shop);
  }

  async day() {
    const { shop } = this;
    shop.at('06:30');
    if (shop.offset === 0) await stockroom.openWithStock(shop);
    await this.#changeRates();
    await this.#beforeOpening();
    await this.#lateShift();
    const shifts = await this.#selling();
    await this.#afterClosing(shifts);
  }

  async #changeRates() {
    const { shop } = this;
    const { vat, changeAfter } = shop.options;
    if (vat !== 'later' || shop.offset !== changeAfter) return;
    shop.store.user = shop.users[0];
    const { data } = await shop.store.get(shop.ids.tax);
    await saveTaxRates(shop.store, { data: { ...data, EffectiveFrom: shop.today, VatRegistered: true }, id: shop.chance.id() });
    shop.record.taxes.push({ from: shop.today, vat: 1200, law: 2000 });
    shop.count('registered for VAT');
  }

  async #beforeOpening() {
    const { shop } = this;
    const { chance, record } = shop;
    await stockroom.goOnWithOrders(shop);
    if (shop.offset % 2 === 0) await stockroom.orderGoods(shop);
    if (chance.is(0.2)) await stockroom.buyDirectly(shop);
    if (chance.is(0.3)) await stockroom.transfer(shop);
    if (chance.is(0.1)) await stockroom.changePrices(shop);
    if (chance.is(0.04)) await stockroom.addItem(shop);
    await office.catchUp(shop);
    if (chance.is(0.25)) await office.writeEntry(shop);
    const [day, period] = [Number(shop.today.slice(8)), monthOf(plus(shop.today, -20))];
    if (day === 6 && period >= monthOf(shop.start) && !record.closed.has(period)) await this.#closeMonth(period);
  }

  async #closeMonth(period) {
    const { shop } = this;
    if (!await this.#close(period) || !shop.chance.is(0.3)) return;
    await office.reopenMonth(shop, period);
    await office.writeEntry(shop, lastDayOf(period));
    await this.#close(period);
  }

  /** The year is closed before its December, as the screen says. */
  async #close(period) {
    const { shop, checks } = this;
    if (period.endsWith('-12')) {
      await office.catchUp(shop, { until: lastDayOf(period), all: true });
      await office.closeYear(shop, Number(period.slice(0, 4)));
    }
    return office.closeMonth(shop, period, checks);
  }

  /** A day that was written on paper is typed in later, when balances of its month may be kept already. */
  async #lateShift() {
    const { shop, checks } = this;
    const { chance, record } = shop;
    const isStartOfMonth = Number(shop.today.slice(8)) <= 4;
    if (!chance.is(isStartOfMonth ? 0.4 : 0.04)) return;
    const date = isStartOfMonth ? plus(`${monthOf(shop.today)}-01`, -chance.from(1, 3)) : shop.earlierDay();
    if (date < shop.start || date >= shop.today) return;
    if (chance.is(0.6)) await shop.keep();
    const shift = await till.openShift(shop, { user: LATE, drawer: 'Paper', date });
    if (!shift) return;
    const owing = chance.one([...record.customers.values()]);
    const sale = await till.sellOne(shop, shift, { count: 3, customer: owing, onAccount: true });
    await till.sellOne(shop, shift);
    await this.#compareKept(date);
    if (chance.is(0.5)) await shop.keep();
    if (sale && chance.is(0.7)) {
      await till.voidSale(shop, shift, sale);
      shop.count('old sales voided');
      await this.#compareKept(date);
    }
    await till.returnGoods(shop, shift, till.soldBefore(shop, shift, { old: true }));
    await till.collect(shop, shift);
    await office.payVoucher(shop, shift);
    await till.closeShift(shop, shift);
    await checks.day(date);
  }

  async #compareKept(date) {
    const { checks, shop } = this;
    for (const day of new Set([date, lastDayOf(monthOf(date)), shop.today])) if (day <= shop.today) await checks.all(['receivables', 'stockAt', 'trialTo', 'payables'], { date: day, to: day });
  }

  async #selling() {
    const { shop } = this;
    const { salesPerDay, chance } = shop;
    const many = salesPerDay > 100;
    const first = [await till.openShift(shop, { user: MORNING, drawer: 'Main' })];
    if (many) first.push(await till.openShift(shop, { user: LATE, drawer: 'Second' }));
    const sales = Math.max(1, Math.round(salesPerDay * (0.75 + chance.next() * 0.5)));
    const change = !many && !chance.is(0.4) ? sales : Math.round(sales * 0.55);
    let open = first.filter(Boolean);
    const all = [...open];
    for (let i = 0; i < sales; i++) {
      shop.at(`${String(8 + Math.floor((i / sales) * HOURS)).padStart(2, '0')}:${String(Math.floor(((i / sales) * HOURS * 60) % 60)).padStart(2, '0')}`);
      if (i === change) {
        const [main] = open;
        await till.closeShift(shop, main);
        const next = await till.openShift(shop, { user: EVENING, drawer: 'Main' });
        open = [next, ...open.slice(1)].filter(Boolean);
        all.push(...[next].filter(Boolean));
      }
      const shift = chance.one(open);
      await till.sellOne(shop, shift);
      await this.#between(shift, sales);
    }
    for (const shift of open) await till.closeShift(shop, shift);
    return all;
  }

  /** What else happens between two sales. The rates are for a shop of twenty sales a day; a busy one has more of it, but not as many times more. */
  async #between(shift, sales) {
    const { shop } = this;
    const { chance } = shop;
    const often = (aDay) => chance.is((aDay * Math.max(1, Math.sqrt(sales / 20))) / sales);
    const events = [
      [1.2, () => till.collect(shop, shift)], [0.7, () => till.returnGoods(shop, shift, till.soldBefore(shop, shift, { old: chance.is(0.3) }))], [0.4, () => till.voidSale(shop, shift)], [0.6, () => till.holdTicket(shop, shift)],
      [0.6, () => till.finishTicket(shop, shift)], [0.25, () => till.startLayaway(shop, shift)], [0.4, () => till.goOnWithLayaway(shop, shift)], [0.4, () => stockroom.paySupplier(shop, shift)], [0.3, () => office.payVoucher(shop, shift)],
      [0.35, () => office.bringToBank(shop, shift)], [0.3, () => stockroom.adjust(shop)], [0.12, () => stockroom.useGoods(shop)], [0.3, () => stockroom.openPack(shop)], [0.15, () => stockroom.sendBack(shop)],
      [0.08, () => stockroom.count(shop, () => till.sellOne(shop, shift, { count: 4 }))], [0.12, () => this.#keepWhileSelling(shift)], [0.05, () => till.payTheMonth(shop, shift)],
    ];
    for (const [aDay, happens] of events) if (often(aDay)) await happens();
  }

  /** Balances are kept in the background while somebody sells. */
  async #keepWhileSelling(shift) {
    const { shop, checks } = this;
    const keeping = shop.keep();
    await till.sellOne(shop, shift);
    await till.collect(shop, shift);
    await stockroom.adjust(shop);
    await keeping;
    await checks.customers(3);
    const end = plus(`${monthOf(shop.today)}-01`, -1);
    if (end >= shop.start) await this.#compareKept(end);
  }

  async #afterClosing(shifts) {
    const { shop, checks } = this;
    const { chance, today, offset, options } = shop;
    shop.at('20:00');
    if (chance.is(0.4)) await office.postDay(shop, today);
    const isBusy = shop.salesPerDay > 100;
    if (!isBusy || offset % 5 === 0) await checks.day(today);
    if (chance.is(0.2)) await checks.ask('cashierPage', { date: today, cashier: shifts[0]?.user ?? MORNING });
    if (weekday(today) === 0 && (!isBusy || offset % options.checkEvery < 7)) await checks.week();
    if (chance.is(0.05)) await checks.kept();
  }

  measure() {
    const { shop, checks } = this;
    return checks.measure(async () => {
      shop.offset++;
      shop.at('08:00');
      const shift = await till.openShift(shop, { user: MORNING, drawer: 'Main' });
      for (let i = 0; i < 20; i++) await till.sellOne(shop, shift, { count: 5, ...(i % 4 === 0 && { onAccount: true }) });
      await till.returnGoods(shop, shift, till.soldBefore(shop, shift, { old: true }));
      await till.collect(shop, shift);
      await till.closeShift(shop, shift);
      await office.postDay(shop, shop.today);
    });
  }

  /** The last month and the year are closed as somebody would in January, and everything is compared once more. */
  async end() {
    const { shop, checks } = this;
    const { record } = shop;
    const year = shop.start.slice(0, 4);
    if (shop.today < `${year}-12-31`) return checks.everything();
    while (shop.today < `${Number(year) + 1}-01-06`) shop.offset++;
    shop.at('09:00');
    await office.catchUp(shop, { all: true });
    for (const period of record.monthsBefore(shop.today).filter((month) => !record.closed.has(month))) await this.#close(period);
    return checks.everything();
  }
}
