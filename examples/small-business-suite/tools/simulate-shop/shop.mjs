// A store in memory with one shop in it, the people who work there, and the only way anything is done: a command of the suite, run as one of them.
import { readFileSync } from 'node:fs';
import { CommandError } from '../../web/engine/errors.mjs';
import { LocalStore } from '../../web/engine/local-store.mjs';
import { ACCOUNTS } from '../../web/parts/books/chart.mjs';
import * as books from '../../web/parts/books/commands.mjs';
import { postWholeDay } from '../../web/parts/books/screens/posting.mjs';
import { collectOwed } from '../../web/parts/books/screens/owed.mjs';
import * as stock from '../../web/parts/inventory/commands.mjs';
import * as till from '../../web/parts/pos/commands.mjs';
import { withApproval } from '../../web/parts/shared/approval.mjs';
import { takeAll } from '../../web/parts/shared/in-parts.mjs';
import { approveLateShift } from '../../web/parts/shared/late-shift.mjs';
import { keepBalances } from '../../web/parts/shared/keep-balances.mjs';
import { ID_CARDS, SUPPLIERS, makeCustomers, makeGoods } from './goods.mjs';
import { Chance, monthOf, pesos, plus, units } from './numbers.mjs';
import { Record } from './record.mjs';

const readJson = (path) => JSON.parse(readFileSync(new URL(path, import.meta.url), 'utf8'));
const packageDocument = readJson('../../package/dist/shop.json');
const selfTransitions = readJson('../../package/dist/self-transitions.json');
/** A shift for an earlier day, with the approval it needs. */
async function openLateShift(store, { approvedBy, reason, ...input }, ctx) {
  const made = await till.openShift(store, input, ctx);
  const { approval, steps } = await approveLateShift(store, { shift: made.result.id, day: input.businessDate, reason, approvedBy }, ctx);
  await ctx.give(steps);
  made.steps[0].data.Approval = approval;
  return made;
}
const commands = { ...till, ...stock, ...books, postWholeDay, collectOwed, openLateShift };

export const ROLES = ['Owner', 'Supervisor', 'Cashier', 'Cashier', 'Cashier', 'Stock clerk', 'Bookkeeper'];
export const [OWNER, SUPERVISOR, , , , CLERK, KEEPER] = ROLES.keys();
export const CASHIERS = [2, 3, 4];
const MEANS = ['Cash', 'EWallet', 'Card', 'Cheque', 'BankTransfer', 'OnCredit'];
const FIRST_RATES = '2020-01-01';
const CREDIT_DAYS = 15;

export const DEFAULTS = { seed: 1, start: '2025-01-01', salesPerDay: 20, lines: 0, vat: 'yes', changeAfter: 160, belowZero: 'Warn', listCap: 10000, goods: 0, checkEvery: 7 };

const RealDate = Date;

/** Some reads ask the clock of the device which day it is, so it must show the day of the shop. */
function setClock(clock) {
  globalThis.Date = class extends RealDate {
    constructor(...args) {
      super(...(args.length > 0 ? args : [clock()]));
    }

    static now() {
      return clock().getTime();
    }
  };
}

export class Shop {
  constructor(options = {}) {
    this.options = { ...DEFAULTS, ...options };
    const { seed, start, salesPerDay } = this.options;
    Object.assign(this, { seed, start, salesPerDay, offset: 0, chance: new Chance(seed * 7919 + 13), ids: {}, findings: new Map(), times: new Map(), commandsRun: 0, compared: 0, orders: [], late: [], record: new Record(), blind: new Map() });
    this.now = new Date(`${start}T06:00:00+08:00`);
    setClock(() => this.now);
    this.#makeStore();
  }

  #makeStore() {
    this.users = ROLES.map((role, i) => ({ id: `20000000-0000-4000-8000-00000000000${i + 1}`, name: `Person ${i + 1}`, role, roles: [role] }));
    const { listCap } = this.options;
    this.store = new LocalStore(packageDocument, { user: this.users[OWNER], selfTransitions, timeZone: 'Asia/Manila', clock: () => this.now, ...(listCap && { listCap }) });
    const { list } = this.store;
    this.store.list = async (...args) => {
      try {
        return await list.apply(this.store, args);
      } catch (error) {
        if (error.cutOff) this.count('lists too long to be read at once');
        throw error;
      }
    };
  }

  get today() {
    return plus(this.start, this.offset);
  }

  /** An earlier day of a month that is still open, for what is written down late. */
  earlierDay() {
    const day = plus(this.today, -this.chance.from(1, 25));
    return day < this.start || this.record.closed.has(monthOf(day)) ? this.today : day;
  }

  count(name, by = 1) {
    this.record.counts[name] = (this.record.counts[name] ?? 0) + by;
  }

  /** The clock only goes forward. Money and goods are entered some seconds apart. */
  tick(seconds = 20) {
    this.now = new Date(this.now.getTime() + seconds * 1000);
  }

  at(time) {
    const wanted = new Date(`${this.today}T${time}:00+08:00`);
    if (wanted > this.now) this.now = wanted;
  }

  ctxOf(user, shift = null) {
    return { now: this.now, businessDate: this.today, user: this.users[user], shift, settings: {}, tenant: {}, id: () => this.chance.id() };
  }

  staff(user) {
    return this.ids[`staff ${user}`];
  }

  // --- The shop before its first day

  async open() {
    const { ids, record, chance, options } = this;
    const steps = [];
    const make = (name, contentType, data) => {
      ids[name] = chance.id();
      steps.push({ op: 'create', contentType, id: ids[name], data });
      return ids[name];
    };
    make('business', 'business', { Name: 'Corner Store', Kind: 'Shop' });
    const isRegistered = options.vat === 'yes';
    make('tax', 'taxSetting', { EffectiveFrom: FIRST_RATES, VatRegistered: isRegistered, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' });
    record.taxes.push({ from: FIRST_RATES, vat: isRegistered ? 1200 : 0, law: 2000 });
    this.users.forEach((user, i) => make(`staff ${i}`, 'staff', { Name: user.name, Position: user.role, UserId: user.id }));
    MEANS.forEach((kind, i) => make(kind, 'payMethod', { Name: kind, Kind: kind, Sort: i + 1, NeedsReference: ['Card', 'EWallet', 'BankTransfer'].includes(kind) }));
    make('store', 'location', { Name: 'Store', Kind: 'Store' });
    make('back', 'location', { Name: 'Stock room', Kind: 'Warehouse' });
    make('stockSetting', 'stockSetting', { BelowZero: options.belowZero, Location: ids.store });
    make('shopSetting', 'shopSetting', { Location: ids.store, BasicRate: 0.05, BasicWeeklyCap: 2500, BasicKinds: 4, OverCredit: 'Approve', CreditDays: CREDIT_DAYS });
    for (const account of ACCOUNTS) make(`account ${account.Code}`, 'account', { ...account });
    this.#listGoods(make);
    this.#listPeople(make);
    for (let i = 0; i < steps.length; i += 100) await this.store.batch(steps.slice(i, i + 100), { key: chance.id() });
    return this;
  }

  #listGoods(make) {
    const { record, chance, options, ids } = this;
    const { items, packs } = makeGoods(chance, options.goods || Math.max(40, Math.min(180, Math.round(this.salesPerDay * 0.8))));
    for (const name of new Set(items.map((item) => item.category))) make(`category ${name}`, 'itemCategory', { Name: name });
    for (const item of items) {
      const reorderAt = item.tracked ? this.#lowMark(item, items.length) : null;
      const id = make(item.code, 'item', { Code: item.code, Name: item.name, Category: ids[`category ${item.category}`], Kind: item.tracked ? 'Goods' : 'Service', Unit: item.unit, Price: pesos(item.price), Cost: item.cost / 10000, TrackStock: item.tracked, DiscountEligible: Boolean(item.isMedicine), ...(reorderAt && { ReorderLevel: units(reorderAt) }) });
      if (item.vat === 'Exempt' || item.isBasic) make(`terms ${item.code}`, 'itemTerms', { Item: id, Vat: item.vat, BasicGoods: Boolean(item.isBasic) });
      const others = item.units.map((unit) => ({ ...unit, id: make(`${item.code} ${unit.name}`, 'itemUnit', { Item: id, Name: unit.name, Factor: unit.factor, Price: pesos(unit.price) }) }));
      record.items.set(id, { ...item, id, units: others, category: ids[`category ${item.category}`], categoryName: item.category, reorderAt });
    }
    this.packs = packs.map(({ pack, piece, factor }) => ({ pack: ids[pack], piece: ids[piece], factor }));
  }

  /** About what is sold of an item in four days, so that goods run low now and then but not always. */
  #lowMark(item, count) {
    const aDay = (this.salesPerDay * (this.options.lines || 3.2)) / count;
    return Math.max(3, Math.round(aDay * (item.isPack ? 1 : 2.2 + 0.1 * (item.units[0]?.factor ?? 0)) * 4)) * 1000;
  }

  #listPeople(make) {
    const { record, chance } = this;
    SUPPLIERS.forEach((one, i) => {
      const id = make(`supplier ${i}`, 'supplier', { Name: one.name, ChargesVat: one.chargesVat, TermsDays: one.terms });
      record.suppliers.set(id, { ...one, id });
    });
    for (const one of makeCustomers(chance, Math.max(14, Math.round(this.salesPerDay / 3)))) {
      const id = make(one.last, 'customer', { LastName: one.last, ...(one.company && { Company: one.company }), ...(one.limit !== null && { CreditLimit: pesos(one.limit) }), ...(one.days !== null && { DaysToPay: one.days }) });
      record.customers.set(id, { ...one, id, days: one.days ?? CREDIT_DAYS, name: one.company || one.last });
    }
    this.cards = ID_CARDS;
  }

  // --- Findings

  /** One line for each kind of difference: the first place it was seen, and how often. */
  differs(kind, detail, extra) {
    const known = this.findings.get(kind);
    if (known) {
      known.count++;
      known.last = this.today;
      return;
    }
    this.findings.set(kind, { kind, count: 1, seed: this.seed, day: this.offset, date: this.today, last: this.today, at: this.now.toISOString(), detail, extra });
  }

  same(kind, expected, found, extra) {
    this.compared++;
    const where = firstDifference(expected, found);
    if (where) this.differs(kind, `${where.path}: expected ${brief(where.a)} found ${brief(where.b)}`, extra);
    return !where;
  }

  async timed(name, work) {
    const from = performance.now();
    try {
      return await work();
    } finally {
      const ms = performance.now() - from;
      const entry = this.times.get(name) ?? { ms: 0, calls: 0, most: 0, last: [] };
      this.times.set(name, { ms: entry.ms + ms, calls: entry.calls + 1, most: Math.max(entry.most, ms), last: [...entry.last.slice(-19), ms] });
    }
  }

  // --- Commands

  /** A command as one of the people, at their drawer or without one. Gives { result, steps }, or null when it was refused although it should not have been. */
  async act(name, input, { user = OWNER, shift = null } = {}) {
    this.tick(this.chance.from(5, 25));
    try {
      const made = await this.timed(name, () => this.#run(name, input, user, shift));
      this.commandsRun++;
      this.count(name);
      return made;
    } catch (error) {
      this.differs(`${name} refused: ${wordsOf(error)}`, `${error.name}: ${error.message}`, { input, role: ROLES[user], stack: error instanceof CommandError ? undefined : error.stack?.slice(0, 1200) });
      return null;
    }
  }

  async #run(name, input, user, shift) {
    this.store.user = this.users[user];
    const give = (steps) => this.#give(steps);
    const made = await withApproval(commands[name], { give })(this.store, input, { ...this.ctxOf(user, shift), give });
    if (made.steps.length > 0) await this.store.batch(made.steps, { key: made.key });
    if (made.result?.update) await this.store.update(made.result.update.id, made.result.update.data);
    return { result: made.result, steps: made.steps };
  }

  /** Whoever agrees sends the approval with their own sign-in. */
  async #give(steps) {
    const before = this.store.user;
    this.store.user = this.users.find((_, i) => this.staff(i) === steps[0].data.ApprovedBy);
    try {
      await this.store.batch(steps, { key: this.chance.id() });
    } finally {
      this.store.user = before;
    }
  }

  /** One payment that is saved in as many parts as it needs, as the screens do it. `onSaved(part)` is told of each part. Gives the result of all of it. */
  payInParts(name, input, onSaved, { user = OWNER, shift = null } = {}) {
    const run = async (command, sent) => {
      this.tick(this.chance.from(5, 25));
      const made = await this.timed(name, () => this.#run(name, sent, user, shift));
      this.commandsRun++;
      this.count(name);
      await onSaved(made);
      return made;
    };
    return takeAll(run, commands[name], input);
  }

  /** What must be refused, with the words that say why. */
  async mistake(what, name, input, words, { user = OWNER, shift = null } = {}) {
    this.store.user = this.users[user];
    try {
      const made = await commands[name](this.store, input, this.ctxOf(user, shift));
      this.differs(`not refused: ${what}`, JSON.stringify(made.result), { input });
    } catch (error) {
      this.count('refused');
      if (!words.test(error.message)) this.differs(`refused with other words: ${what}`, error.message, { input });
    }
  }

  /** What the screens of the owner do in the background. It is not waited for here. */
  keep() {
    this.count('balances kept');
    this.store.user = this.users[OWNER];
    this.keeping = keepBalances(this.store, this.ctxOf(OWNER));
    return this.keeping;
  }

  async entry(id) {
    const found = await this.store.get(id);
    return found && { ...found.data, id, state: found.state };
  }
}

const brief = (value) => String(JSON.stringify(value)).slice(0, 260);
const wordsOf = (error) => String(error.message).replace(/PHP [\d,.]+/g, 'PHP #').replace(/\d+/g, '#').slice(0, 120);

/** The first place where two plain values are not the same: { path, a, b }, or null. */
export function firstDifference(a, b, path = '') {
  if (Object.is(a, b) || (a === 0 && b === 0)) return null;
  if (typeof a !== 'object' || typeof b !== 'object' || a === null || b === null || Array.isArray(a) !== Array.isArray(b)) return { path, a, b };
  for (const key of new Set([...Object.keys(a), ...Object.keys(b)])) {
    const found = firstDifference(a[key], b[key], path ? `${path}.${key}` : key);
    if (found) return found;
  }
  return null;
}
