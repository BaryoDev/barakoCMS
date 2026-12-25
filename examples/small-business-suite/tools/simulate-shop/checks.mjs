// Asks the suite for every figure a screen, a list or a report shows, and puts it beside the shop's own record.
import { lastDayOf, monthOf, plus } from './numbers.mjs';
import { ANSWERS } from './answers.mjs';
import { plainly } from './plain.mjs';

/** The answers that come from kept balances when there are some. */
const FROM_KEPT = ['receivables', 'payables', 'stockAt', 'valuation', 'trialTo', 'trial', 'sheet', 'months'];
const TOO_LONG = /too many|more than|longer than/i;

export class Checks {
  constructor(shop) {
    this.shop = shop;
    this.asked = new Map();
  }

  /** Reads one answer and compares it. `asOwner` because that is who sees everything. */
  async ask(name, args = {}, how = '') {
    const { shop } = this;
    const { read, shape, own } = ANSWERS[name];
    shop.store.user = shop.users[0];
    let raw;
    try {
      raw = await shop.timed(`read ${name}${how}`, () => read(shop.store, args, shop.ctxOf(0), shop));
    } catch (error) {
      if (error.cutOff && TOO_LONG.test(error.message)) shop.count(`refused as too long: ${name}${how}`);
      else shop.differs(`${name} failed: ${String(error.message).slice(0, 80)}`, error.stack?.slice(0, 900), args);
      return;
    }
    this.asked.set(name, { raw, args });
    shop.same(name, own(shop.record, args, shop), shape(raw, args, shop), args);
  }

  async all(names, args) {
    for (const name of names) await this.ask(name, args);
  }

  /** At the end of a day: the drawers, the page of the day and what is owed. */
  async day(date) {
    const { record } = this.shop;
    for (const shift of record.shiftsOn.get(date) ?? []) await this.ask('shift', { id: shift });
    await this.all(['day', 'dayPage', 'receivables', 'held', 'layaways', 'soldList'], { date, from: date, to: date });
  }

  /** The figures the till and the desk look up one customer with. */
  async customers(count) {
    const { chance, record, today } = this.shop;
    const busy = [...record.customers.keys()].filter((id) => record.owedBy(id) !== 0);
    for (const customer of [...chance.some(busy, count), chance.one([...record.customers.keys()])]) {
      await this.ask('credit', { customer });
      await this.ask('account', { customer, date: today });
      const from = plus(today, -chance.from(5, 60));
      const { name } = record.customers.get(customer);
      for (const account of ['1120', '2110']) await this.ask('person', { account, who: customer, name, from: plus(today, -30), to: today });
      await this.ask('statement', { customer, from, to: today });
      await this.ask('tillStatement', { customer, from, to: plus(today, -chance.from(0, 4)) });
    }
  }

  async goods(count, date = this.shop.today) {
    const { chance, record } = this.shop;
    await this.all(['stockNow', 'stockList', 'valuation', 'checkStock', 'toOrder', 'orders'], { date });
    for (const level of chance.some([...record.levels.values()], count)) await this.ask('card', { level, from: plus(date, -chance.from(3, 40)), to: date });
  }

  async suppliers(date = this.shop.today) {
    const { chance, record } = this.shop;
    await this.all(['payables', 'suppliers'], { date });
    for (const { id, name } of record.suppliers.values()) await this.ask('person', { account: '2010', who: id, name, from: plus(date, -30), to: date });
    await this.ask('supplier', { supplier: chance.one([...record.suppliers.keys()]), from: plus(date, -20), to: date });
  }

  async range(from, to) {
    await this.all(['sold', 'byDay', 'byCategory', 'byCashier', 'byItem', 'byPrice', 'byProfit', 'byHour', 'byMeans', 'discounts', 'returnsAndVoids', 'soldList', 'movement', 'adjustments', 'bySupplier', 'boughtItems'], { from, to });
  }

  async books(from, to) {
    await this.all(['trial', 'income', 'cashBook', 'vat', 'journal', 'vouchers', 'deposits'], { from, to });
    await this.all(['trialTo', 'sheet'], { to });
    await this.ask('ledger', { from, to, account: this.shop.chance.one(['1010', '1120', '1210', '2010', '2210', '4110', '5010']) });
  }

  async week() {
    const { today, chance } = this.shop;
    const from = plus(today, -6);
    await this.customers(6);
    await this.goods(8);
    await this.suppliers();
    await this.range(from, today);
    await this.books(from, today);
    await this.all(['months'], {});
    await this.ask('daysLeft', { from: plus(today, -20), to: today });
    await this.earlier(plus(today, -chance.from(1, 75)));
    await this.ask('accounts', { date: today });
  }

  /** The balances of an earlier day, which must not have changed because of what came later unless it was dated then. */
  async earlier(day) {
    const { start } = this.shop;
    const date = day < start ? start : day;
    await this.all(['receivables', 'payables', 'stockAt', 'valuation'], { date });
    await this.ask('trialTo', { to: date });
  }

  async month(shop, period) {
    const [from, to] = [`${period}-01`, lastDayOf(period)];
    await this.range(from, to);
    await this.books(from, to);
    await this.earlier(to);
    await this.ask('daysLeft', { from, to });
    await this.all(['months'], {});
  }

  /** How long the till and every report take now, each asked twice, over the last day, the last month and the whole time. */
  async measure(sell) {
    const { shop } = this;
    const { today, start, record, chance } = shop;
    shop.times = new Map();
    await sell();
    const customer = [...record.customers.keys()].sort((a, b) => record.accountsOf(b).length - record.accountsOf(a).length)[0];
    const { name } = record.customers.get(customer);
    const [supplier] = record.suppliers.keys();
    const level = chance.one([...record.levels.values()]);
    const id = record.shiftsOn.get(today)?.at(-1) ?? [...record.shifts.keys()].at(-1);
    for (const [from, how] of [[plus(today, -29), ''], [start, ', the whole time']]) {
      const args = { customer, name, who: customer, account: '1120', supplier, level, id, cashier: 2, date: today, from, to: today };
      const names = how ? Object.keys(ANSWERS).filter((one) => /\{ (customer, |supplier, |account, |account, name, )?from/.test(String(ANSWERS[one].read))) : Object.keys(ANSWERS);
      for (const one of [...names, ...names]) await this.ask(one, args, how);
    }
  }

  /** Every closed month again, and the whole time in one. */
  async everything() {
    const { shop } = this;
    const months = new Set();
    for (let day = shop.start; day <= shop.today; day = plus(day, 1)) months.add(monthOf(day));
    for (const period of months) await this.month(shop, period);
    await this.range(shop.start, shop.today);
    await this.books(shop.start, shop.today);
    await this.customers(1000);
    await this.goods(60);
    await this.suppliers();
    await this.ask('accounts', { date: shop.today });
    await this.kept();
  }

  /** What is worked out from kept balances, against the same with every entry read. */
  async kept() {
    const { shop } = this;
    const heads = (await shop.store.list('keptBalance', { where: { Part: 0 }, upTo: 1e7 })).map(({ data }) => data.Until);
    const days = [...new Set(heads)].sort().slice(-3).flatMap((day) => [plus(day, -3), day, plus(day, 2)]);
    for (const date of [...days, shop.today].filter((day) => day >= shop.start && day <= shop.today)) {
      const args = { date, to: date, from: plus(date, -9) };
      for (const name of FROM_KEPT) {
        await this.ask(name, args);
        await this.#plain(name, args);
      }
    }
  }

  async #plain(name, args) {
    const { shop } = this;
    const { read, shape } = ANSWERS[name];
    let kept;
    try {
      kept = shape(await read(shop.store, args, shop.ctxOf(0), shop), args, shop);
    } catch (error) {
      if (!error.cutOff || !TOO_LONG.test(error.message)) throw error;
      return shop.count(`refused as too long: ${name}`);
    }
    const plain = shape(await read(plainly(shop.store), args, shop.ctxOf(0), shop), args, shop);
    return shop.same(`${name}, kept against a full count`, plain, kept, args);
  }
}
