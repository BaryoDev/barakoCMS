// A small hotel in memory, made for one comparison and worked with the same commands and reports the screens use.
import { dec } from '../../engine/decimal.mjs';
import { LocalStore } from '../../engine/local-store.mjs';
import { run } from '../../engine/run.mjs';
import { packageDocument, selfTransitions } from '../../package/suite.mjs';
import { ACCOUNTS } from '../../parts/books/chart.mjs';
import * as commands from '../../parts/hotel/commands.mjs';
import { bill } from '../../parts/hotel/reports.mjs';
import { addDays } from '../../shell/dates.mjs';

const OWNER = { id: '40000000-0000-4000-8000-000000000001', name: 'Sample owner', role: 'Owner', roles: ['Owner'] };
const DAY = '2026-03-05';
const MEANS = { cash: 'Cash', credit_card: 'Card', check: 'Cheque', charge_to_account: 'OnCredit', from_deposit: 'FromDeposit' };
const NAMES = { charge: 'Sample charge', package: 'Sample package', gone: 'Charge taken off later' };
const REASON = 'As in the facts given';

const isBlank = (value) => value === null || value === undefined || value === '';
/** A figure of the facts. One left blank stands for nothing. */
export const figure = (value) => dec(isBlank(value) ? 0 : value);
export const number = (value) => figure(value).toNumber();
export const isAbove = (value) => figure(value).cmp(0) > 0;
export const isBelow = (value) => figure(value).cmp(0) < 0;
export const isZero = (value) => figure(value).isZero();
const rateOr = (value, usual) => number(isBlank(value) ? usual : value);
export const methodOf = (payType) => MEANS[payType];

/** Whether the facts hold a figure below zero, or one the suite has no room for, such as a discount of more than 100 percent. */
export function hasFigureOutOfBounds(facts, name = '') {
  if (facts && typeof facts === 'object') return Object.entries(facts).some(([key, value]) => hasFigureOutOfBounds(value, Array.isArray(facts) ? name : key));
  if (!/^-?\d+(\.\d+)?$/.test(String(facts))) return false;
  const most = name.includes('percent') ? 100 : ['vat_rate', 'senior_pwd_rate'].includes(name) ? 1 : Infinity;
  return Number(facts) < 0 || Number(facts) > most; // Not in exact decimals: the name of a room can have more digits than those hold.
}

/** What the suite refuses gives null. Any other failure is a fault here and is passed on. */
export async function attempt(work) {
  try {
    return await work();
  } catch (error) {
    if (error.name === 'CommandError') return null;
    throw error;
  }
}

export class Desk {
  #count = 0;
  #rooms = new Map();

  static async open({ day = DAY, vatRate, seniorRate } = {}) {
    const desk = new Desk();
    desk.ctx = { user: OWNER, shift: null, settings: {}, id: () => crypto.randomUUID() };
    desk.at(day);
    desk.store = new LocalStore(packageDocument, { user: OWNER, selfTransitions, timeZone: 'Asia/Manila', clock: () => desk.ctx.now });
    await desk.addAll([
      ['taxSetting', {
        EffectiveFrom: '1900-01-01', VatRegistered: rateOr(vatRate, '0.12') !== 0, VatRate: rateOr(vatRate, '0.12'), PricesIncludeVat: true, SeniorRate: rateOr(seniorRate, '0.20'), PwdRate: rateOr(seniorRate, '0.20'),
        ServiceRate: 0, RoomShare: 'OwnShare',
      }],
      ['staff', { Name: OWNER.name, Position: 'Owner', UserId: OWNER.id }],
      ...Object.values(MEANS).map((kind) => ['payMethod', { Name: kind, Kind: kind }]),
      ...ACCOUNTS.map((account) => ['account', { ...account }]),
    ]);
    return desk;
  }

  /** The clock can be past midnight while the business day is still the one before. */
  at(day, time = '09:00', businessDate = day) {
    Object.assign(this.ctx, { businessDate, now: new Date(`${day}T${time}:00+08:00`) });
  }

  get day() {
    return this.ctx.businessDate;
  }

  async addAll(rows) {
    const steps = rows.map(([contentType, data]) => ({ op: 'create', contentType, id: crypto.randomUUID(), data }));
    await this.store.batch(steps);
    return steps.map((step) => step.id);
  }

  async add(contentType, data) {
    return (await this.addAll([[contentType, data]]))[0];
  }

  /** The owner is signed in, so what needs an approval gets it from the owner, by the same helper as on the screens. */
  async do(name, input) {
    return (await run(this.store, commands[name], input, this.ctx)).result;
  }

  /** Whether the suite would do this, without doing it. */
  async allows(name, input) {
    return Boolean(await attempt(() => commands[name](this.store, input, this.ctx)));
  }

  bill(booking) {
    return bill(this.store, { booking });
  }

  /** Nobody has two shifts open on one day, so each one after the first is opened by somebody else, with their own sign-in. */
  async #comesOnDuty() {
    const user = { ...OWNER, id: crypto.randomUUID(), name: this.#next('Supervisor') };
    await this.add('staff', { Name: user.name, Position: 'Supervisor', UserId: user.id });
    this.ctx.user = user;
    this.store.user = user;
  }

  async openShift({ drawer = 'Front desk', openingCount, openingCash } = {}) {
    if (this.ctx.shift) await this.#comesOnDuty();
    this.ctx.shift = (await this.do('openShift', { drawer, openingCount, openingCash: openingCount ? undefined : openingCash ?? 0 })).shift;
    return this.ctx.shift;
  }

  #next(name) {
    this.#count += 1;
    return `${name} ${this.#count}`;
  }

  /** A room of this name that is free on the day. The facts can name one room twice for a day, and then a second one stands in. */
  async #roomFor({ room: code = this.#next('Room'), isHall = false }, day) {
    const key = `${isHall}|${code}`;
    const known = this.#rooms.get(key) ?? this.#rooms.set(key, []).get(key);
    let room = known.find((one) => !one.days.has(day));
    if (!room) {
      const name = known.length === 0 && !isHall ? code : this.#next(code);
      const type = await this.add('roomType', { Name: this.#next('Type'), Use: isHall ? 'Function' : 'Guest' });
      room = { type, id: await this.add('room', { Code: name, RoomType: type }), days: new Set() };
      known.push(room);
    }
    room.days.add(day);
    return room;
  }

  /** The room with a price list entry made for this night. */
  async #wanted(night, day) {
    const { id, type } = await this.#roomFor(night, day);
    const rate = await this.add('roomRate', { RoomType: type, Name: this.#next('Price'), RoomOnly: number(night.price), ExtraBed: number(night.bedPrice), ExtraBreakfast: number(night.breakfastPrice) });
    return { room: id, rate, extraBeds: number(night.beds), extraBreakfasts: number(night.breakfasts) };
  }

  /** One booking with a room for each night given: { date, room, price, isHall, beds, bedPrice, breakfasts, breakfastPrice }. Gives each night its room. */
  async book(nights, { guest = 'Sample', adults = 1, ...more } = {}) {
    // A booking always holds a room or a hall, so one without either gets a hall that costs nothing.
    const wanted = (nights.length > 0 ? nights : [{ isHall: true, price: 0 }]).map((night, i) => ({ night, i, date: night.date ?? this.day })).sort((a, b) => (a.date < b.date ? -1 : a.date > b.date ? 1 : a.i - b.i));
    const rooms = [];
    let booking;
    for (const { night, i, date } of wanted) {
      const room = await this.#wanted(night, date);
      if (booking) await this.do('addRoom', { booking, ...room, from: date, to: addDays(date, 1) });
      else ({ booking } = await this.do('book', { customer: { LastName: guest || 'Sample' }, rooms: [room], arrival: date, departure: addDays(date, 1), adults, ...more }));
      rooms[i] = { room: room.room, date };
    }
    return { booking, rooms };
  }

  /** The charge of the room itself for each of these nights. */
  async roomLines(booking, rooms) {
    const { lines, nights } = await this.bill(booking);
    return rooms.map(({ room, date }) => {
      const held = nights.find((n) => n.Room === room && n.Night === date);
      return lines.find((line) => line.RoomNight === held.id && ['Room', 'Function'].includes(line.Kind));
    });
  }

  /** An amount below zero is a deduction, whatever it was for. */
  async charge(booking, { kind = 'Other', name = NAMES.charge, price: given, qty = 1 }) {
    const price = isBlank(given) ? 0 : given;
    if (isBelow(price)) return this.do('addCharge', { booking, kind: 'Deduction', description: name, unitPrice: String(price), qty, reason: REASON });
    if (kind === 'Package') return this.package(booking, { price });
    const item = kind === 'Item' ? await this.add('item', { Code: this.#next('Item'), Name: name, Kind: 'Goods', Unit: 'piece', Price: number(price) }) : undefined;
    return this.do('addCharge', { booking, kind, item, description: name, unitPrice: String(price), qty });
  }

  /** The price is for the group, and every guest given here is an extra one. */
  async package(booking, { price, guests, guestPrice }) {
    const pack = await this.add('hotelPackage', { Name: this.#next(NAMES.package), Price: number(price), GuestsIncluded: 0, ExtraGuestPrice: number(guestPrice) });
    return this.do('addCharge', { booking, package: pack, guests: number(guests) });
  }

  pay(booking, amount, { payType = 'cash', ...more } = {}) {
    return this.do('takePayment', { booking, method: methodOf(payType), amount: String(amount), ...more });
  }

  /**
   * A payment that was really made, also when it is more than is owed now. The suite takes no more than is owed, so there the charge it was
   * for was still on the bill at the time, and is taken off after it.
   */
  async payMade(booking, amount, { isRemoved = false, ...more } = {}) {
    if (!isAbove(amount)) return null;
    const paid = isRemoved ? null : await attempt(() => this.pay(booking, amount, more));
    if (paid) return paid;
    const { balance } = (await this.bill(booking)).totals;
    const { line } = await this.charge(booking, { name: NAMES.gone, price: dec(amount).add(isRemoved && balance > 0 ? 0 : dec(balance).neg()).toFixed(2) });
    const late = await this.pay(booking, amount, more);
    await this.do('voidCharge', { line, reason: REASON });
    return late;
  }

  deposit(booking, amount) {
    return isAbove(amount) ? this.do('takeDeposit', { booking, method: 'Cash', amount: String(amount) }) : null;
  }

  senior(booking, { entitled = 1, people = 1, lines } = {}) {
    const ids = Array.from({ length: entitled }, (_, i) => `sample ${i + 1}`);
    return this.do('applyDiscount', { booking, lines, discount: { kind: 'Senior', people, entitled, ids, names: ids } });
  }

  promo(booking, { percent, amount, lines }) {
    return this.do('applyDiscount', { booking, lines, discount: { kind: 'Promo', percentOff: percent, amountOff: amount } });
  }
}

/** What a discount is meant to take off, by its kind: { percent, amount }, or null for nothing. */
export function sizeOf({ kind = 'none', percent, amount } = {}) {
  const size = { percent: kind.startsWith('percent') && isAbove(percent) ? String(percent) : undefined, amount: ['amount', 'percent_then_amount'].includes(kind) && isAbove(amount) ? String(amount) : undefined };
  return size.percent || size.amount ? size : null;
}
