#!/usr/bin/env node
// Runs a made-up 40-room hotel day after day through the real commands on LocalStore, and keeps its own record beside it:
// whole centavos and its own arithmetic. Every day the two are compared. It looks for bugs; it is not a score.
//
//   node tools/simulate-year.mjs --seed 1 --days 365            one seed from the first day
//   node tools/simulate-year.mjs --seeds 1,2,3,4 --days 365     a process for each seed, side by side
//     --state DIR     keep the state there and go on from it, so that a year fits in several short runs
//     --seconds 50    stop at the end of a day after this long (needs --state)
//     --skip a,b      leave out events, by the names given to wants() below
//     --pace 0.4      fewer guests; --start 2026-01-01, the first day; --change-after 160, the day VAT and prices change
//     --vat no        a business that is not registered for VAT; --vat later, one that registers on the day the prices change
//     --ledger-every 5, --look-back 2     check the guest ledger every fifth day, and two finished days each evening
//     --profile       say where the time went; --full, the differences without cutting them short
//
// On the first of each month the owner closes the month before, and after 31 December the year.
// Every difference is printed once with its seed, day and input, and counted after that.

import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { deserialize, serialize } from 'node:v8';
import { CommandError } from '../web/engine/errors.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { ACCOUNTS, CODES } from '../web/parts/books/chart.mjs';
import * as books from '../web/parts/books/commands.mjs';
import * as bookReports from '../web/parts/books/reports.mjs';
import * as hotel from '../web/parts/hotel/commands.mjs';
import { mirrorId } from '../web/parts/hotel/commands/lines.mjs';
import * as reports from '../web/parts/hotel/reports.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';

const { closeMonth, closeYear, postEntry } = books;
const commands = { ...hotel, closeMonth, closeYear, postEntry };
const readJson = (path) => JSON.parse(readFileSync(new URL(path, import.meta.url), 'utf8'));
export const packageDocument = readJson('../package/dist/hotel.json');
const selfTransitions = readJson('../package/dist/self-transitions.json');

// --- Days, chance and centavos ------------------------------------------------------------------

const DAY_MS = 86400000;
const plus = (day, n) => new Date(Date.parse(`${day}T00:00:00Z`) + n * DAY_MS).toISOString().slice(0, 10);
const nightsFrom = (day, n) => Array.from({ length: n }, (_, i) => plus(day, i));
const later = (a, b) => (a > b ? a : b);
const cents = (amount) => Math.round(Number(amount) * 100);
const pesos = (amount) => amount / 100;
const sum = (rows, of) => rows.reduce((total, row) => total + of(row), 0);

/** num / den in whole numbers, a half going away from zero. */
function share(num, den) {
  const whole = Math.floor((2 * Math.abs(num) + den) / (2 * den));
  return num < 0 ? -whole : whole;
}

/** Repeatable chance: its whole state is one number, so a saved run goes on as if it had never stopped. */
class Chance {
  constructor(state) {
    this.state = state >>> 0;
  }

  next() {
    this.state = (this.state + 0x6d2b79f5) >>> 0;
    let t = Math.imul(this.state ^ (this.state >>> 15), this.state | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  }

  is(share_) {
    return this.next() < share_;
  }

  from(low, high) {
    return low + Math.floor(this.next() * (high - low + 1));
  }

  one(list) {
    return list[Math.floor(this.next() * list.length)];
  }

  shuffled(list) {
    return list.map((value) => [this.next(), value]).sort((a, b) => a[0] - b[0]).map(([, value]) => value);
  }

  /** weights: [[value, weight]] */
  weighted(weights) {
    let left = this.next() * sum(weights, ([, weight]) => weight);
    for (const [value, weight] of weights) if ((left -= weight) < 0) return value;
    return weights.at(-1)[0];
  }

  id() {
    const hex = Array.from({ length: 4 }, () => Math.floor(this.next() * 4294967296).toString(16).padStart(8, '0')).join('');
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-4${hex.slice(13, 16)}-a${hex.slice(17, 20)}-${hex.slice(20)}`;
  }
}

// --- The hotel's own rules, written a second time -------------------------------------------------

const AMOUNTS = { gross: 'Gross', lessVat: 'LessVat', lawOff: 'StatutoryDiscount', ownOff: 'OtherDiscount', vatable: 'VatableSales', vat: 'VatAmount', exempt: 'ExemptSales', service: 'ServiceCharge', total: 'LineTotal' };
const NO_VAT_FOR = new Set(['Senior', 'PWD']);
const BY_LAW = new Set(['Senior', 'PWD', 'Athlete', 'SoloParent']);
const LAW_COVERS = new Set(['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Restaurant', 'Other']);

/** What one charge comes to. qty is in thousandths, rates in hundredths of a percent, money in centavos; prices include VAT. free is the part of a deduction that has none. */
export function priced({ qty, unit, vatRate, serviceRate, discount, free = 0 }) {
  const gross = share(qty * unit, 1000);
  const law = BY_LAW.has(discount?.kind) ? discount : null;
  const own = discount && !law ? discount : null;
  const entitled = law ? share(gross * law.entitled, law.people) : 0;
  const noVat = law && NO_VAT_FOR.has(law.kind);
  const beforeVat = noVat ? share(entitled * 10000, 10000 + vatRate) : entitled;
  const due = law ? share(noVat ? entitled * (10000 - law.rate) : entitled * (10000 - law.rate), noVat ? 10000 + vatRate : 10000) : 0;
  const rest = gross - entitled;
  const restDue = own && rest > 0 ? Math.max(0, share(rest * (10000 - (own.percent ?? 0)), 10000) - (own.off ?? 0)) : rest;
  // Without a rate, as in a business that is not registered, there is no VAT to be free of.
  const exempt = vatRate === 0 ? 0 : noVat ? due : free;
  const taxed = restDue + due - exempt;
  const vat = share(taxed * vatRate, 10000 + vatRate);
  const service = share((taxed - vat + exempt) * serviceRate, 10000);
  return { gross, lessVat: entitled - beforeVat, lawOff: beforeVat - due, ownOff: rest - restDue, vatable: taxed - vat, vat, exempt, service, total: taxed + exempt + service };
}

const ratesOf = ({ vatRate, serviceRate }) => `${vatRate} ${serviceRate}`;
const worth = ({ amounts }) => amounts.exempt + amounts.vatable + amounts.vat;

/** The part of a deduction without VAT: as much of it as of the charges with the same rates, counted by what the guest pays for each. */
function freePart(deduction, charges) {
  const taken = charges.filter((line) => line.kind !== 'Deduction');
  const own = taken.filter((line) => ratesOf(line) === ratesOf(deduction) && worth(line) !== 0);
  const from = own.length > 0 ? own : taken;
  const all = sum(from, worth);
  return all > 0 ? share(share(deduction.qty * deduction.unit, 1000) * sum(from, (line) => line.amounts.exempt), all) : 0;
}

/** One line for each pair of rates on the bill, by what was charged at them. The largest takes what the rounding leaves. */
function deductedOver(line, charges) {
  const groups = [...Map.groupBy(charges.filter((one) => one.kind !== 'Deduction'), ratesOf).values()].map((lines) => ({ vatRate: lines[0].vatRate, serviceRate: lines[0].serviceRate, worth: sum(lines, worth) }))
    .filter((group) => group.worth > 0).sort((a, b) => b.worth - a.worth);
  const parts = groups.map((group) => share(line.unit * group.worth, sum(groups, (one) => one.worth)));
  if (groups.length > 0) parts[0] = line.unit - sum(parts.slice(1), (part) => part);
  const lines = groups.length === 0 ? [line] : groups.map(({ vatRate, serviceRate }, i) => ({ ...line, vatRate, serviceRate, unit: parts[i] })).filter((part) => part.unit !== 0);
  return lines.map((part) => ({ ...part, free: freePart(part, charges) }));
}

const freedom = ({ discount }) => (BY_LAW.has(discount?.kind) ? `${NO_VAT_FOR.has(discount.kind)} ${discount.people} ${discount.entitled}` : '');

const ZERO_AMOUNTS = Object.fromEntries(Object.keys(AMOUNTS).map((name) => [name, 0]));
/** Only charges with a rate count as vatable in a report. The others have a row of their own. */
function added(lines) {
  const total = lines.reduce((all, { amounts }) => Object.fromEntries(Object.keys(AMOUNTS).map((name) => [name, all[name] + amounts[name]])), ZERO_AMOUNTS);
  const outside = sum(lines.filter((line) => line.vatRate === 0), (line) => line.amounts.vatable);
  return { ...total, vatable: total.vatable - outside, outside };
}
const negative = (amounts) => Object.fromEntries(Object.entries(amounts).map(([name, amount]) => [name, 0 - amount]));

const TYPES = [
  { name: 'Standard', beds: 2, price: 149900, breakfast: 174900, bed: 40000, meal: 18050, rooms: 16 }, { name: 'Twin', beds: 2, price: 180000, breakfast: 210000, bed: 40000, meal: 18050, rooms: 10 },
  { name: 'Deluxe', beds: 3, price: 243750, breakfast: 278550, bed: 52500, meal: 19525, rooms: 9 }, { name: 'Family', beds: 5, price: 320000, breakfast: 390000, bed: 52500, meal: 19525, rooms: 5 },
];
const ITEMS = [
  { code: 'TOWEL', name: 'Extra towel', price: 7500, open: false }, { code: 'LAUNDRY', name: 'Laundry, per kilo', price: 8950, open: true, parts: true },
  { code: 'WATER', name: 'Bottled water', price: 3500, open: true }, { code: 'VAN', name: 'Van to the port', price: 45000, open: false },
];
const MEANS = { Cash: CODES.cash, Card: CODES.cardClearing, Cheque: CODES.chequesOnHand, EWallet: CODES.eWallet, BankTransfer: CODES.bank, OnCredit: CODES.receivable, FromDeposit: CODES.depositsHeld };
const STAFF = [['Ona Reyes', 'Owner'], ['Sol Cruz', 'Supervisor'], ['Dan Lim', 'Front desk'], ['Mia Cortes', 'Front desk'], ['Rey Soto', 'Front desk']];
const NAMES = ['Abad', 'Bello', 'Cinco', 'Dizon', 'Estrada', 'Flores', 'Garcia', 'Hizon', 'Ignacio', 'Jimenez', 'Katigbak', 'Lazaro', 'Manalo', 'Navarro', 'Ocampo', 'Pineda'];
const FIRST = ['Ana', 'Ben', 'Carla', 'Dante', 'Elena', 'Felix', 'Grace', 'Hector', 'Ines', 'Jose', 'Karen', 'Leo'];

// Rules only the store can hold answer in their own sentence
const IN_WORDS = /^(A shift is (used and )?closed by its own cashier|Money goes into and out of your own drawer)/;
const PAID_OUT = new Set(['Refund', 'DepositReturn']);
const isMoney = (payment) => !['OnCredit', 'FromDeposit'].includes(payment.means);
const signed = (payment) => (PAID_OUT.has(payment.kind) ? -payment.amount : payment.amount);

/** The simulation's own books. Plain data only, so that it can be saved between runs. */
class Record {
  bookings = new Map();
  lines = new Map();
  payments = new Map();
  shifts = new Map();
  /** customer -> centavos, for who has a credit limit */
  limits = new Map();
  /** room -> night -> { booking, id } */
  held = new Map();
  rooms = new Map();
  linesOn = new Map();
  taxes = [];
  journal = new Map();
  /** month -> { account: centavos } */
  monthly = new Map();
  days = new Map();
  counts = {};

  tax(day) {
    return this.taxes.filter((tax) => tax.from <= day).sort((a, b) => (a.from < b.from ? 1 : -1))[0];
  }

  addLine(line) {
    this.lines.set(line.id, line);
    this.bookings.get(line.booking).lines.push(line.id);
    if (!this.linesOn.has(line.date)) this.linesOn.set(line.date, []);
    this.linesOn.get(line.date).push(line.id);
  }

  addPayment(payment) {
    this.payments.set(payment.id, payment);
    this.bookings.get(payment.booking).payments.push(payment.id);
    this.shifts.get(payment.shift).payments.push(payment.id);
  }

  linesOf = (booking) => booking.lines.map((id) => this.lines.get(id));
  posted = (booking) => this.linesOf(booking).filter((line) => !line.voided);
  standing = (booking) => this.linesOf(booking).filter((line) => !line.gone && !line.back);
  paymentsOf = (booking) => booking.payments.map((id) => this.payments.get(id)).filter((payment) => !payment.voided);
  dated = (day) => (this.linesOn.get(day) ?? []).map((id) => this.lines.get(id)).filter((line) => !line.voided);
  inShift = (shift) => shift.payments.map((id) => this.payments.get(id)).filter((payment) => !payment.voided);
  left = (payment) => payment.amount - sum([...this.paymentsOf(this.bookings.get(payment.booking))].filter((other) => other.refundOf === payment.id), (other) => other.amount);

  owed(booking) {
    const of = (kind) => sum(this.paymentsOf(booking).filter((payment) => payment.kind === kind), (payment) => payment.amount);
    const paid = of('Payment') + of('DepositUse') - of('Refund');
    const charges = added(this.posted(booking));
    return { charges, paid, refunded: of('Refund'), deposit: of('Deposit') - of('DepositUse') - of('DepositReturn'), balance: charges.total - paid };
  }

  /** Every stay of a customer together, as the credit limit counts it. */
  owedBy(customer) {
    return sum([...this.bookings.values()].filter((booking) => booking.customer === customer), (booking) => this.onAccount(booking));
  }

  /** The nights slept in that nobody charged. The charge may stand on the bill of somebody else. */
  uncharged(nights) {
    const charged = new Set([...this.lines.values()].filter((line) => line.kind === 'Room' && !line.gone && !line.back).map((line) => line.nref));
    return nights.filter((night) => !charged.has(night.id));
  }

  /** Charged to the customer's account for this stay and not collected yet. */
  onAccount(booking) {
    const rows = this.paymentsOf(booking);
    return sum(rows.filter((payment) => payment.means === 'OnCredit'), signed) - sum(rows.filter((payment) => payment.kind === 'OnAccount'), signed);
  }

  cashIn(shift) {
    return shift.opening + sum(this.inShift(shift).filter((payment) => payment.means === 'Cash'), signed);
  }

  holder(room, night) {
    return this.held.get(room).get(night) ?? null;
  }

  isFree(room, nights) {
    return nights.every((night) => !this.held.get(room).has(night));
  }

  /** The booking whose guest is in the room now, whether or not their nights are over. */
  /** Who took a key and has not given it back, also when the nights in that room are over. */
  guestIn(room) {
    return [...this.bookings.values()].find((booking) => booking.state === 'InHouse' && booking.rooms.includes(room)) ?? null;
  }
}

const lastNight = (booking) => booking.nights.map((night) => night.night).sort().at(-1);
const firstNight = (booking) => booking.nights.map((night) => night.night).sort()[0];

// --- The simulated desk ---------------------------------------------------------------------------

class Stop extends Error {}

export class Simulation {
  constructor({ seed = 1, start = '2026-01-01', skip = [], ledgerEvery = 1, lookBack = 3, changeAfter = 160, pace = 1, vat = 'yes' } = {}) {
    Object.assign(this, { vat, seed, start, skip: new Set(skip), ledgerEvery, lookBack, changeAfter, pace, chance: new Chance(seed * 7919), offset: 0, times: new Map(), findings: new Map(), record: new Record(), ids: {} });
    this.ctx = { now: new Date(`${start}T07:00:00+08:00`), businessDate: start, user: null, shift: null, settings: {}, id: () => this.chance.id() };
    this.changes = 0;
    this.commandsRun = 0;
  }

  get today() {
    return this.ctx.businessDate;
  }

  wants(name) {
    return !this.skip.has(name);
  }

  async open() {
    this.#makeStore();
    await this.#setUp();
    return this;
  }

  #makeStore() {
    this.users = STAFF.map(([name, role], i) => ({ id: `10000000-0000-4000-8000-00000000000${i + 1}`, name, role, roles: [role] }));
    this.store = new LocalStore(packageDocument, { user: this.users[0], selfTransitions, timeZone: 'Asia/Manila', clock: () => this.ctx.now });
    this.store.on('change', () => { this.changes++; });
    this.as(0);
  }

  as(index) {
    this.ctx.user = this.users[index];
    this.store.user = this.users[index];
  }

  asClerk() {
    this.as(this.chance.from(2, 4));
  }

  asAnother(clerk) {
    this.as(2 + ((clerk - 1) % 3));
  }

  /** Money goes only into one's own drawer, so after a supervisor the clerk whose shift it is goes on. */
  backAtDesk() {
    this.as(this.record.shifts.get(this.ctx.shift).cashier);
  }

  /** A clerk names the supervisor who approved. */
  get approved() {
    return { approvedBy: this.ids['Sol Cruz'], reason: 'Agreed with the supervisor' };
  }

  at(time, more = 0) {
    this.ctx.now = new Date(`${plus(this.today, more)}T${time}:00+08:00`);
  }

  async #setUp() {
    const { ids, record, chance } = this;
    const steps = [];
    const make = (name, contentType, data) => {
      ids[name] = chance.id();
      steps.push({ op: 'create', contentType, id: ids[name], data });
    };
    make('business', 'business', { Name: 'Forty Rooms Inn', Kind: 'Hotel', LateUntil: '16:00', LateRate: 0.5 });
    make('tax', 'taxSetting', { EffectiveFrom: '2024-01-01', VatRegistered: this.vat === 'yes', VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' });
    record.taxes.push({ from: '2024-01-01', vat: this.vat === 'yes' ? 1200 : 0, senior: 2000, service: 0 });
    for (const user of this.users) make(user.name, 'staff', { Name: user.name, Position: user.role, UserId: user.id });
    for (const kind of Object.keys(MEANS)) make(kind, 'payMethod', { Name: kind, Kind: kind, NeedsReference: ['Card', 'EWallet', 'BankTransfer'].includes(kind) });
    for (const type of TYPES) {
      make(type.name, 'roomType', { Name: type.name, Use: 'Guest', Capacity: type.beds });
      make(`${type.name} price`, 'roomRate', { RoomType: ids[type.name], Name: 'Normal', RoomOnly: pesos(type.price), WithBreakfast: pesos(type.breakfast), ExtraBed: pesos(type.bed), ExtraBreakfast: pesos(type.meal), DefaultFor: ids[type.name] });
    }
    for (const item of ITEMS) make(item.code, 'item', { Code: item.code, Name: item.name, Kind: 'Service', Unit: 'piece', Price: pesos(item.price), DiscountEligible: item.open });
    make('agent', 'agent', { Name: 'Bay Tours', Percent: 7.5, Amount: 50 });
    this.prices = Object.fromEntries(TYPES.map(({ name, price, breakfast, bed, meal }) => [name, { price, breakfast, bed, meal }]));
    let code = 100;
    for (const type of TYPES) {
      for (let i = 0; i < type.rooms; i++) {
        make(`room ${++code}`, 'room', { Code: String(code), RoomType: ids[type.name] });
        record.rooms.set(ids[`room ${code}`], { code: String(code), type: type.name, state: 'Clean' });
        record.held.set(ids[`room ${code}`], new Map());
      }
    }
    for (const account of ACCOUNTS) make(`account ${account.Code}`, 'account', { ...account });
    for (let i = 0; i < steps.length; i += 100) await this.store.batch(steps.slice(i, i + 100), { key: chance.id() });
    this.customers = [];
  }

  // Findings

  /** One line for each kind of difference: the first place it was seen, and how often. */
  differs(kind, detail, extra) {
    const known = this.findings.get(kind);
    if (known) {
      known.count++;
      known.seen.push(this.offset);
      return;
    }
    this.findings.set(kind, { kind, count: 1, seed: this.seed, day: this.offset, date: this.today, at: this.ctx.now.toISOString(), detail, extra, seen: [this.offset] });
  }

  same(kind, expected, found, extra) {
    const [a, b] = [JSON.stringify(expected), JSON.stringify(found)];
    if (a !== b) this.differs(kind, `expected ${a.slice(0, 700)} found ${b?.slice(0, 700)}`, extra);
    return a === b;
  }

  /** Two lists of bookings: only the ones that are in one and not the other, with what the record knows of them. */
  sameBookings(kind, expected, found, extra) {
    const facts = (ids, others) => ids.filter((id) => !others.includes(id)).map((id) => {
      const { arrival, departure, state, arrived, left, leftClock, nights } = this.record.bookings.get(id) ?? {};
      return { booking: id, arrival, departure, state, arrived, left, leftClock, nights: nights?.map((night) => night.night) };
    });
    const [missing, added_] = [facts(expected, found), facts(found, expected)];
    if (missing.length + added_.length > 0) this.differs(kind, JSON.stringify({ missing: missing.slice(0, 2), added: added_.slice(0, 2) }), extra);
  }

  async timed(name, work) {
    const from = performance.now();
    try {
      return await work();
    } finally {
      const entry = this.times.get(name) ?? { ms: 0, calls: 0 };
      this.times.set(name, { ms: entry.ms + performance.now() - from, calls: entry.calls + 1 });
    }
  }

  // Running a command and holding it against the plan

  /**
   * plan says what should come of it: { lines: [new], undo: [line], nights: [{ room, night }], release: [night], then(result) }.
   * Gives the result, or null when the command was refused although it should not have been.
   */
  async act(name, input, plan = {}) {
    let built;
    try {
      built = await this.timed(name, async () => {
        const made = await this.#asked(name, input);
        await this.store.batch(made.steps, { key: made.key });
        return made;
      });
    } catch (error) {
      this.differs(`${name} refused: ${wordsOf(error)}`, `${error.name}: ${error.message}`, { input, user: this.ctx.user.role, clock: this.ctx.now, stack: error instanceof CommandError ? undefined : error.stack });
      return null;
    }
    this.commandsRun++;
    this.record.counts[name] = (this.record.counts[name] ?? 0) + 1;
    await this.#hold(name, input, built, plan);
    return built.result;
  }

  /** The approver sends the approval with their own sign-in, before the clerk sends the rest. */
  #command(name, ctx = this.ctx) {
    return (input) => withApproval(commands[name], { give: (steps) => this.#give(steps) })(this.store, input, ctx);
  }

  async #give(steps) {
    const [before, changes] = [this.store.user, this.changes];
    this.store.user = this.users.find((user) => this.ids[user.name] === steps[0].data.ApprovedBy);
    try {
      await this.store.batch(steps, { key: this.chance.id() });
    } finally {
      this.store.user = before;
      this.changes = changes;
    }
  }

  /** A clerk who is told that something needs an approval goes and asks for it. How often that happens is counted. */
  async #asked(name, input) {
    try {
      return await this.#command(name)(input);
    } catch (error) {
      if (!(error instanceof CommandError) || input.approvedBy || !/needs the approval/.test(error.message)) throw error;
      this.record.counts[`${name}, approval asked`] = (this.record.counts[`${name}, approval asked`] ?? 0) + 1;
      return this.#command(name)({ ...this.approved, ...input, ...(input.reason === undefined && { reason: this.approved.reason }) });
    }
  }

  async #hold(name, input, { steps, result }, plan) {
    const { record } = this;
    const reversals = (plan.undo ?? []).filter((line) => line.date < this.today);
    const voids = (plan.undo ?? []).filter((line) => line.date >= this.today);
    if (plan.then) plan.then(result);
    const problems = [];
    const created = steps.filter((step) => step.op === 'create' && step.contentType === 'folioLine');
    const transitions = (wanted) => steps.filter((step) => step.op === 'transition' && step.transition === wanted).map((step) => step.id).sort();
    const expect = (what, a, b) => { if (JSON.stringify(a) !== JSON.stringify(b)) problems.push(`${what}: expected ${JSON.stringify(a).slice(0, 300)} found ${JSON.stringify(b).slice(0, 300)}`); };
    expect('charges voided', voids.map((line) => line.id).sort(), name === 'voidPayment' ? [] : transitions('Void'));
    expect('nights released', (plan.release ?? []).map((night) => night.id).sort(), transitions('Release'));

    for (const night of plan.release ?? []) record.held.get(night.room).delete(night.night);
    for (const step of steps.filter((s) => s.op === 'create' && s.contentType === 'roomNight')) {
      const night = (plan.nights ?? []).find((n) => !n.id && n.room === step.data.Room && n.night === step.data.Night);
      if (!night) problems.push(`night ${step.data.Night} was held and not expected`);
      else if (record.holder(night.room, night.night)) problems.push(`night ${night.night} is held twice`);
      if (!night) continue;
      night.id = step.id;
      record.held.get(night.room).set(night.night, { id: step.id, booking: night.booking ?? null });
    }
    expect('nights held', 0, (plan.nights ?? []).filter((night) => !night.id).length);

    for (const line of [...voids, ...reversals]) line.gone = true;
    for (const line of voids) line.voided = true;
    const lines = [
      ...reversals.map((line) => ({ ...line, id: mirrorId(line.id), back: line.id, gone: false, date: this.today, qty: -line.qty, amounts: negative(line.amounts) })),
      ...(plan.lines ?? []).map((line) => ({ ...line, nref: line.night_ ? line.night_.id : line.nref, amounts: priced(line) })),
    ];
    for (const line of lines) {
      const at = created.findIndex((step) => (line.id ? step.id === line.id : !step.taken && fits(step, line)));
      if (at < 0) {
        problems.push(`no ${line.back ? 'reversal' : 'charge'} for ${line.kind} ${line.night ?? line.date} of ${line.amounts.total}`);
        continue;
      }
      const [step] = created.splice(at, 1);
      line.id = step.id;
      delete line.night_;
      record.addLine(line);
      await this.#checkLine(name, input, line);
    }
    if (created.length > 0) problems.push(`${created.length} charges more than expected, first ${JSON.stringify(created[0].data).slice(0, 300)}`);
    if (problems.length > 0) {
      this.differs(`${name}: ${problems[0].replace(/[0-9a-f]{8}-[0-9a-f-]{27}|\d[\d-]*/g, '#').slice(0, 70)}`, problems.slice(0, 4).join('; '), { input });
      const touched = new Set([...lines, ...(plan.undo ?? [])].map((line) => line.booking));
      for (const id of [...touched, input.booking].filter(Boolean)) await this.#adopt(record.bookings.get(id));
    }
  }

  async #checkLine(name, input, line) {
    const { data } = await this.store.get(line.id);
    const found = Object.fromEntries(Object.entries(AMOUNTS).map(([own, field]) => [own, cents(data[field] ?? 0)]));
    // A charge with a promo is taken back at the price after the promo, so gross and promo differ on that line alone.
    const compared = line.back && line.amounts.ownOff !== 0 ? { ...line.amounts, gross: found.gross, ownOff: found.ownOff } : line.amounts;
    if (!this.same(`${name}: amounts of a ${line.back ? 'reversal' : 'charge'}`, compared, found, { input, stored: data })) line.amounts = { ...found, gross: line.amounts.gross };
  }

  /** After a difference the record takes what the store has, so that one bug is not reported again every day. */
  async #adopt(booking) {
    if (!booking) return;
    const { record } = this;
    const before = new Set(booking.lines);
    for (const entry of await this.store.list('folioLine', { where: { Booking: booking.id } })) {
      const { data } = entry;
      const known = record.lines.get(entry.id);
      if (known) {
        known.voided = entry.state === 'Voided';
        known.gone ||= known.voided;
        before.delete(entry.id);
        continue;
      }
      const amounts = Object.fromEntries(Object.entries(AMOUNTS).map(([own, field]) => [own, cents(data[field] ?? 0)]));
      record.addLine({
        id: entry.id, booking: booking.id, kind: data.Kind, date: data.BusinessDate, night: data.Night, nref: data.RoomNight, room: data.Room, qty: Math.round(data.Qty * 1000), unit: cents(data.UnitPrice),
        vatRate: Math.round(data.VatRate * 10000), serviceRate: Math.round((data.ServiceRate ?? 0) * 10000), discount: null, item: null, amounts,
        voided: entry.state === 'Voided', gone: entry.state === 'Voided', back: data.Qty < 0 ? mirrorId(entry.id) : undefined,
      });
      if (data.Qty < 0 && record.lines.has(mirrorId(entry.id))) record.lines.get(mirrorId(entry.id)).gone = true;
    }
    for (const id of before) record.lines.get(id).voided = record.lines.get(id).gone = true;
  }

  /** A mistake. It must be refused in words, and nothing may change. */
  async mistake(what, name, input, { ctx = this.ctx } = {}) {
    const before = this.changes;
    try {
      const { steps, key } = await this.#command(name, ctx)(input);
      await this.store.batch(steps, { key });
    } catch (error) {
      if (!(error instanceof CommandError) && !IN_WORDS.test(error.message)) this.differs(`mistake "${what}" is refused without words for the clerk`, `${error.name} ${error.status ?? ''}: ${error.message}`, { input });
      if (this.changes !== before) this.differs(`mistake "${what}" changed something`, error.message, { input });
      this.record.counts.refused = (this.record.counts.refused ?? 0) + 1;
      return;
    }
    this.differs(`mistake "${what}" was accepted`, name, { input });
    throw new Stop(`"${what}" was accepted, so the record no longer fits.`);
  }

  /** Sent past the commands, as a changed page could: the store itself must refuse it. */
  async forged(what, steps, why = /./) {
    const before = this.changes;
    try {
      await this.store.batch(steps, { key: this.chance.id() });
    } catch (error) {
      if (![403, 409, 422].includes(error.status)) this.differs(`forged "${what}" stopped with something else`, `${error.name}: ${error.message}`);
      if (!why.test(error.message)) this.differs(`forged "${what}" was refused for another reason`, error.message);
      if (this.changes !== before) this.differs(`forged "${what}" changed something`, error.message);
      this.record.counts.forged = (this.record.counts.forged ?? 0) + 1;
      return;
    }
    this.differs(`forged "${what}" was accepted`, JSON.stringify(steps[0].data).slice(0, 300));
    throw new Stop(`"${what}" was accepted, so the record no longer fits.`);
  }

  /** What a clerk could try without the owner or a supervisor. */
  async forgeries(payment) {
    const { ids, chance } = this;
    const { data } = await this.store.get(payment.id);
    const { Number: _, Tendered, Change, Approval, ApprovedBy, ...paid } = data;
    const refund = (more) => ({ op: 'create', contentType: 'payment', id: chance.id(), data: { ...paid, Kind: 'Refund', RefundOf: payment.id, Shift: this.ctx.shift, BusinessDate: this.today, PaidAt: this.ctx.now.toISOString(), Seq: 900, Amount: 0.01, ...more } });
    const approval = { op: 'create', contentType: 'approval', id: chance.id(), data: { Action: 'Refund', Subject: payment.booking, Amount: 0.01, RequestedBy: ids[this.ctx.user.name], ApprovedBy: ids['Sol Cruz'], Reason: 'x', BusinessDate: this.today } };
    // With a turn, as anybody can take one: what is tried is whether the approval is asked for.
    const inDrawer = (steps) => inTurn({ id: () => crypto.randomUUID() }, { bills: [payment.booking], shifts: [this.ctx.shift] }, steps);
    await this.forged('a refund without an approval', inDrawer([refund()]), /approval/);
    await this.forged('a refund that only names the supervisor', inDrawer([refund({ ApprovedBy: ids['Sol Cruz'] })]), /approval/);
    await this.forged('an approval a clerk writes for the supervisor', inDrawer([approval, refund({ Approval: approval.id })]), /Forbidden|sign-in/);
  }

  // Lines of the record

  line(booking, kind, { unit, qty = 1000, date = this.today, discount = null, tax = this.record.tax(date), ...more }) {
    return { booking: booking.id, kind, date, qty, unit, vatRate: tax.vat, serviceRate: tax.service, discount, ...more };
  }

  /** Charges that get or lose a discount by law take the deductions of the bill with them. */
  withDeductions(booking, plan) {
    if (plan.undo.every((line, i) => freedom(line) === freedom(plan.lines[i]))) return plan;
    const left = this.record.standing(booking).filter((line) => !plan.undo.includes(line));
    const after = [...left, ...plan.lines.map((line) => ({ ...line, amounts: priced(line) }))];
    for (const line of left.filter((one) => one.kind === 'Deduction')) {
      const free = freePart(line, after);
      if (free === (line.free ?? 0)) continue;
      plan.undo.push(line);
      plan.lines.push(this.instead(line, { free }));
    }
    return plan;
  }

  /** The offer that costs least; on equal prices the one by law. offers are checked for the kind first. */
  best(line, offers) {
    const open = offers.filter((offer) => line.kind !== 'Deduction' && (!BY_LAW.has(offer.kind) || LAW_COVERS.has(line.kind)));
    const all = open.map((discount) => ({ discount, total: priced({ ...line, discount }).total }));
    all.sort((a, b) => a.total - b.total || Number(BY_LAW.has(b.discount.kind)) - Number(BY_LAW.has(a.discount.kind)));
    return { ...line, discount: all[0]?.discount ?? null };
  }

  offers(input, people, day) {
    const { senior } = this.record.tax(day);
    return [input ?? []].flat().map((d) => (BY_LAW.has(d.kind)
      ? { kind: d.kind, rate: d.percentOff ? d.percentOff * 100 : senior, people: d.people ?? people, entitled: d.entitled, ids: d.ids.join(', ') }
      : { kind: d.kind, percent: Math.round((d.percentOff ?? 0) * 100), off: cents(d.amountOff ?? 0) }));
  }

  discountFor(people) {
    const { chance } = this;
    const entitled = chance.from(1, Math.min(people, 2));
    const law = (kind, more = {}) => ({ kind, people, entitled, ids: Array.from({ length: entitled }, () => `${kind}-${chance.from(1000, 9999)}`), names: ['Sample Guest'], ...more });
    const promo = () => (chance.is(0.75) ? { kind: 'Promo', percentOff: chance.one([5, 10, 12.5, 15, 33]) } : { kind: chance.one(['Promo', 'Manual']), amountOff: chance.one([100, 250, 333.33]) });
    return chance.weighted([[() => null, 66], [() => law('Senior'), 12], [() => law('PWD'), 6], [promo, 9], [() => [law('Senior'), promo()], 5], [() => law('Athlete'), 1], [() => law('SoloParent', { percentOff: 10 }), 1]])();
  }

  // Money

  async pay(booking, amount, means = this.means()) {
    const { chance, record } = this;
    const input = { booking: booking.id, method: this.ids[means], amount: pesos(amount), reference: `REF-${chance.from(100, 999)}` };
    if (means === 'Cash' && chance.is(0.7)) input.tendered = pesos(Math.ceil(amount / 50000) * 50000);
    if (means === 'Cheque') Object.assign(input, { bank: 'Sample Bank', chequeNumber: String(chance.from(10000, 99999)) });
    const balance = record.owed(booking).balance - amount;
    const limit = record.limits.get(booking.customer);
    const over = means !== 'OnCredit' ? 0 : limit === undefined ? amount : Math.max(0, record.owedBy(booking.customer) + amount - limit);
    const result = await this.act('takePayment', input, { then: (r) => {
      this.same('takePayment: balance and change', [balance, input.tendered ? cents(input.tendered) - amount : 0], [cents(r.balance), cents(r.change)], { input });
      this.keepPayment(r, booking, 'Payment', means, amount);
    } });
    if (result && means === 'OnCredit') {
      const { Approval } = (await this.store.get(result.payment)).data;
      const agreed = Approval ? cents((await this.store.get(Approval)).data.Amount) : 0;
      this.same('on account: what the supervisor agrees to is what goes over the limit', over, agreed, { input, limit });
      record.counts[over > 0 ? 'on account with an approval' : 'on account within the limit'] = (record.counts[over > 0 ? 'on account with an approval' : 'on account within the limit'] ?? 0) + 1;
    }
    return result;
  }

  keepPayment(result, booking, kind, means, amount, more = {}) {
    this.record.addPayment({ id: result.payment, booking: booking.id, kind, means, amount, shift: this.ctx.shift, ...more });
  }

  means() {
    return this.chance.weighted([['Cash', 60], ['Card', 15], ['EWallet', 12], ['BankTransfer', 5], ['Cheque', 4], ['OnCredit', 4]]);
  }

  async deposit(booking, amount) {
    const means = this.chance.weighted([['Cash', 6], ['EWallet', 3], ['BankTransfer', 1]]);
    return this.act('takeDeposit', { booking: booking.id, method: this.ids[means], amount: pesos(amount), reference: 'REF-D' }, { then: (r) => this.keepPayment(r, booking, 'Deposit', means, amount) });
  }

  async useDeposit(booking, amount) {
    const input = { booking: booking.id, ...(this.chance.is(0.5) && amount === Math.min(this.record.owed(booking).deposit, this.record.owed(booking).balance) ? {} : { amount: pesos(amount) }) };
    return this.act('useDeposit', input, { then: (r) => {
      this.same('useDeposit: amount', amount, cents(r.amount), { input });
      this.keepPayment(r, booking, 'DepositUse', 'FromDeposit', amount);
    } });
  }

  async returnDeposit(booking, amount = this.record.owed(booking).deposit) {
    const last = this.record.paymentsOf(booking).filter((payment) => payment.kind === 'Deposit').at(-1);
    return this.act('returnDeposit', { booking: booking.id, amount: pesos(amount), reference: 'REF-R', ...this.approved, reason: 'Not needed' }, { then: (r) => this.keepPayment(r, booking, 'DepositReturn', last.means, amount) });
  }

  async refund(payment, amount) {
    const booking = this.record.bookings.get(payment.booking);
    const means = payment.kind === 'DepositUse' ? 'Cash' : payment.means;
    return this.act('refundPayment', { payment: payment.id, amount: pesos(amount), ...this.approved }, { then: (r) => this.keepPayment(r, booking, 'Refund', means, amount, { refundOf: payment.id }) });
  }

  /** Brings a booking to nothing owed, counting that these charges will go when the guest leaves. */
  async settle(booking, going = []) {
    const { record, chance } = this;
    let { balance, deposit } = record.owed(booking);
    balance -= sum(going, (line) => line.amounts.total);
    for (const payment of record.paymentsOf(booking).reverse()) {
      if (balance >= 0) break;
      if (!['Payment', 'DepositUse'].includes(payment.kind)) continue;
      const amount = Math.min(record.left(payment), -balance, payment.means === 'OnCredit' ? record.onAccount(booking) : Infinity);
      if (amount > 0 && await this.refund(payment, amount)) balance += amount;
    }
    if (balance > 0 && deposit > 0) {
      const amount = Math.min(balance, deposit);
      if (await this.useDeposit(booking, amount)) [balance, deposit] = [balance - amount, deposit - amount];
    }
    while (balance > 0) {
      const amount = chance.is(0.2) && balance > 20000 ? chance.from(10000, balance - 1) : balance;
      if (!await this.pay(booking, amount)) return false;
      balance -= amount;
    }
    if (deposit > 0) await this.returnDeposit(booking);
    return balance === 0;
  }

  async giveLimit(customer) {
    const { data } = await this.store.get(customer);
    const limit = this.chance.one([0, 200000, 1500000, 9999999]);
    this.as(0);
    await this.store.update(customer, { ...data, CreditLimit: pesos(limit) });
    this.backAtDesk();
    this.record.limits.set(customer, limit);
  }

  // Shifts

  async openShift(drawer = 'Front') {
    const opening = 500000 + this.chance.from(0, 40) * 2525;
    const result = await this.act('openShift', { drawer, openingCash: pesos(opening) });
    if (!result) throw new Stop('No shift could be opened.');
    this.record.shifts.set(result.shift, { id: result.shift, date: this.today, drawer, opening, payments: [], open: true, cashier: this.users.indexOf(this.ctx.user) });
    this.ctx.shift = result.shift;
    return result.shift;
  }

  async closeShift(id = this.ctx.shift) {
    const { record, chance } = this;
    const shift = record.shifts.get(id);
    const slips = (...means) => sum(record.inShift(shift).filter((payment) => means.includes(payment.means)), signed);
    const expected = { cash: record.cashIn(shift), card: slips('Card'), cheque: slips('Cheque'), other: slips('EWallet', 'BankTransfer') };
    // Money given back can pass what is in the drawer; then nothing is left to count.
    shift.counted = Math.max(0, expected.cash + (chance.is(0.15) ? chance.from(-200, 200) * 25 : 0));
    const input = { shift: id, counted: { cash: pesos(shift.counted), card: pesos(Math.max(0, expected.card)) }, note: shift.counted === expected.cash ? '' : 'Counted twice' };
    if (chance.is(0.05)) {
      this.asAnother(shift.cashier);
      await this.mistake('closing the shift of another clerk', 'closeShift', input);
    }
    this.as(chance.is(0.1) ? 1 : shift.cashier);
    const result = await this.act('closeShift', input);
    if (!result) throw new Stop('The shift could not be closed.');
    this.same('closeShift: expected amounts', expected, Object.fromEntries(Object.keys(expected).map((key) => [key, cents(result.expected[key])])), { shift: id });
    this.same('closeShift: over or short', shift.counted - expected.cash, cents(result.overShort), { shift: id });
    shift.open = false;
    shift.closing = expected.cash;
    if (this.ctx.shift === id) this.ctx.shift = null;
  }

  async changeShift(time) {
    await this.closeShift();
    this.at(time);
    this.asClerk();
    await this.openShift();
  }

  /** Another clerk helps at a second drawer for an hour. */
  async secondDesk() {
    const { chance, record } = this;
    const first = this.ctx.shift;
    this.asAnother(record.shifts.get(first).cashier);
    await this.openShift('Back');
    await this.mistake('one person in two drawers', 'openShift', { drawer: 'Garden', openingCash: 100 });
    for (const booking of chance.shuffled(this.inState('InHouse')).slice(0, 3)) {
      const { balance } = record.owed(booking);
      if (balance > 1) await this.pay(booking, chance.from(1, balance));
    }
    await this.closeShift();
    this.ctx.shift = first;
    this.backAtDesk();
  }

  // Bookings

  freeRooms(nights, type) {
    return this.chance.shuffled([...this.record.rooms].filter(([id, room]) => (!type || room.type === type) && this.record.isFree(id, nights)).map(([id]) => id));
  }

  async book({ arrival, count, now, source }) {
    const { chance, record } = this;
    const nights = nightsFrom(arrival, count);
    const ready = (id) => !now || (record.rooms.get(id).state === 'Clean' && !record.guestIn(id));
    const rooms = this.freeRooms(nights).filter(ready).slice(0, chance.weighted([[1, 88], [2, 9], [3, 3]])).slice(0, count > 12 ? 1 : count > 7 ? 2 : 3);
    if (rooms.length === 0) return null;
    // One save holds fewer nights with extras: docs/known-limits.md.
    const mayHaveExtras = count * rooms.length <= 20;
    const wanted = rooms.map((room) => {
      const prices = this.prices[record.rooms.get(room).type];
      const breakfast = chance.is(0.35);
      const price = chance.is(0.06) ? chance.from(1000, 2500) * 100 + chance.from(0, 99) : null;
      return { room, breakfast, extraBeds: mayHaveExtras && chance.is(0.1) ? chance.from(1, 2) : 0, extraBreakfasts: 0, price, unit: price ?? (breakfast ? prices.breakfast : prices.price), bed: prices.bed, meal: prices.meal };
    });
    for (const room of wanted) if (room.extraBeds > 0 && chance.is(0.5)) room.extraBreakfasts = 1;
    const adults = chance.from(1, 2 * rooms.length);
    const children = chance.is(0.15) ? 1 : 0;
    const discount = this.discountFor(adults + children);
    const deposit = source !== 'WalkIn' && chance.is(0.45) ? chance.from(5, 40) * 10050 : 0;
    const input = {
      customer: this.customers.length > 20 && chance.is(0.3) ? { id: chance.one(this.customers) } : { LastName: chance.one(NAMES), FirstName: chance.one(FIRST), Phone: '0900 555 0100' },
      rooms: wanted.map(({ room, breakfast, extraBeds, extraBreakfasts, price }) => ({ room, breakfast, extraBeds, extraBreakfasts, ...(price !== null && { price: pesos(price) }) })), arrival, departure: plus(arrival, count), adults, children, source,
      agent: source === 'Agent' ? this.ids.agent : null, discount, checkInNow: now, deposit: deposit ? { method: this.ids.Cash, amount: pesos(deposit) } : null, ...this.approved,
    };
    const booking = { state: now ? 'InHouse' : 'Reserved', arrival, departure: plus(arrival, count), source, people: adults + children, rooms, nights: [], lines: [], payments: [], arrived: now ? this.today : null, left: null };
    const plan = { nights: [], lines: [] };
    for (const night of nights) for (const room of wanted) this.planNight(plan, booking, room, night, discount);
    const total = sum(plan.lines, (line) => priced(line).total);
    const result = await this.act('book', input, { ...plan, then: (r) => {
      booking.id = r.booking;
      record.bookings.set(booking.id, booking);
      for (const each of [...plan.nights, ...plan.lines]) each.booking = booking.id;
      this.customers.push(r.customer);
      booking.customer = r.customer;
      this.same('book: total', total, cents(r.total), { input });
    } });
    if (!result) return null;
    booking.nights = plan.nights;
    if (!record.limits.has(booking.customer) && chance.is(0.4)) await this.giveLimit(booking.customer);
    if (deposit) {
      const [first] = await this.store.list('payment', { where: { Booking: booking.id } });
      this.keepPayment({ payment: first.id }, booking, 'Deposit', 'Cash', deposit);
    }
    return booking;
  }

  /** One room for one night: what is held, and what it is charged. A promo is for the room only. */
  planNight(plan, booking, { room, unit, extraBeds, extraBreakfasts, bed, meal, breakfast }, night, discount) {
    const held = { room, night, breakfast };
    plan.nights.push(held);
    const offers = this.offers(discount, booking.people, night);
    const byLaw = offers.filter((offer) => BY_LAW.has(offer.kind));
    const base = { date: night, night, room, night_: held };
    plan.lines.push(this.best(this.line(booking, 'Room', { ...base, unit }), offers));
    if (extraBeds > 0) plan.lines.push(this.best(this.line(booking, 'ExtraBed', { ...base, unit: bed, qty: extraBeds * 1000 }), byLaw));
    if (extraBreakfasts > 0) plan.lines.push(this.best(this.line(booking, 'ExtraBreakfast', { ...base, unit: meal, qty: extraBreakfasts * 1000 }), byLaw));
  }

  inState(state) {
    return [...this.record.bookings.values()].filter((booking) => booking.state === state);
  }

  async checkIn(booking) {
    const { record } = this;
    const rooms = [...new Set(booking.nights.filter((night) => night.night === later(this.today, firstNight(booking))).map((night) => night.room))];
    for (const room of rooms) {
      const inside = record.guestIn(room);
      if (inside) {
        if (this.wants('check-room-is-empty')) await this.wouldRefuse('a second guest checks in to a room whose guest has not left', 'checkIn', { booking: booking.id });
        return false;
      }
      if (record.rooms.get(room).state !== 'Clean') await this.clean(room);
    }
    const result = await this.act('checkIn', { booking: booking.id, idShown: 'Passport' });
    if (result) Object.assign(booking, { state: 'InHouse', arrived: this.today, rooms });
    return Boolean(result);
  }

  /** Builds the steps only, for a mistake the suite may let through: nothing is saved. */
  async wouldRefuse(what, name, input) {
    try {
      await commands[name](this.store, input, this.ctx);
    } catch {
      return;
    }
    this.differs(what, name, { input });
  }

  async clean(room) {
    if (await this.act('setRoomState', { room, state: this.chance.one(['Clean', 'Inspected']) })) this.record.rooms.get(room).state = 'Clean';
  }

  goingWith(nights, booking) {
    const ids = new Set(nights.map((night) => night.id));
    return this.record.standing(booking).filter((line) => ids.has(line.nref));
  }

  async leave(booking, { note } = {}) {
    const { record } = this;
    const day = later(this.today, clockDay(this.ctx.now));
    const unused = booking.nights.filter((night) => night.night >= day && night.night > firstNight(booking));
    const going = this.goingWith(unused, booking);
    if (!note && !await this.settle(booking, going)) return false;
    const slept = booking.nights.filter((night) => !unused.includes(night));
    const isFree = record.uncharged(slept).length > 0;
    if (isFree && this.ctx.user.role === 'Front desk') await this.mistake('leaving after a night that nobody charged', 'checkOut', { booking: booking.id });
    const result = await this.act('checkOut', { booking: booking.id, balanceNote: note ?? (isFree ? 'The night was a gift' : undefined), ...(isFree && this.approved) }, { undo: going, release: unused });
    if (!result) return false;
    Object.assign(booking, { state: 'CheckedOut', nights: slept, left: this.today, leftClock: clockDay(this.ctx.now) });
    await this.lookAtRooms(booking);
    return true;
  }

  /** Which rooms wait for housekeeping is taken from the store. A room with somebody else in it must not be among them. */
  async lookAtRooms(booking) {
    for (const id of new Set([...booking.rooms, ...booking.nights.map((night) => night.room)])) {
      const [newest] = await this.store.list('roomState', { where: { Room: id }, limit: 1 });
      const room = this.record.rooms.get(id);
      const isDirty = newest?.data.State === 'Dirty';
      const inside = this.record.guestIn(id);
      if (isDirty && room.state !== 'Dirty' && inside && inside !== booking) this.differs('a room goes to housekeeping while another guest is in it', room.code, { booking: booking.id, inside: inside.id });
      room.state = isDirty ? 'Dirty' : 'Clean';
    }
  }

  async end(booking, name, reason) {
    const result = await this.act(name, { booking: booking.id, reason }, { undo: this.record.standing(booking), release: booking.nights });
    if (!result) return;
    Object.assign(booking, { state: name === 'cancelBooking' ? 'Cancelled' : 'NoShow', nights: [] });
    const { deposit } = this.record.owed(booking);
    if (deposit === 0) return;
    if (this.chance.is(0.5)) {
      const fee = Math.min(deposit, this.chance.from(3, 10) * 10000);
      await this.charge(booking, { kind: 'Other', description: 'Fee', unitPrice: pesos(fee) }, this.line(booking, 'Other', { unit: fee }));
      await this.useDeposit(booking, Math.min(this.record.owed(booking).balance, deposit));
      if (this.record.owed(booking).balance > 0) await this.pay(booking, this.record.owed(booking).balance);
    }
    if (this.record.owed(booking).deposit > 0) await this.returnDeposit(booking);
  }

  charge(booking, input, lines) {
    return this.act('addCharge', { booking: booking.id, ...this.approved, ...input }, { lines: [lines].flat() });
  }

  async extend(booking, count) {
    const { record } = this;
    const last = lastNight(booking);
    const from = booking.nights.filter((night) => night.night === last);
    const nights = nightsFrom(plus(last, 1), count);
    const input = { booking: booking.id, departure: plus(last, 1 + count) };
    if (!from.every((night) => record.isFree(night.room, nights))) return this.mistake('longer into a taken night', 'extendStay', input);
    const plan = { nights: [], lines: [] };
    for (const night of nights) {
      for (const old of from) {
        const held = { room: old.room, night, breakfast: old.breakfast, booking: booking.id, priceOf: old.priceOf };
        plan.nights.push(held);
        // What that night cost, even when its charge now stands on another bill, or the price of the list when nobody was charged for it.
        const charges = ['Room', 'ExtraBed', 'ExtraBreakfast'].map((kind) => this.costOf(old, kind)).filter(Boolean);
        if (!charges.some((line) => line.kind === 'Room')) {
          const list = this.prices[this.typeOfPrice(old)];
          plan.lines.push(this.line(booking, 'Room', { date: later(night, this.today), night, room: old.room, night_: held, unit: old.breakfast ? list.breakfast : list.price }));
        }
        for (const line of charges) plan.lines.push(this.renewed(line, { booking: booking.id, date: later(night, this.today), night, room: old.room, night_: held }));
      }
    }
    if (await this.act('extendStay', input, plan)) booking.nights.push(...plan.nights);
  }

  costOf(night, kind) {
    const lines = [...this.record.lines.values()].filter((line) => line.nref === night.id && line.kind === kind && !line.back);
    return lines.find((line) => !line.gone) ?? (lines.some((line) => line.gone && !line.voided) ? lines.at(-1) : null);
  }

  /** The same charge on another day: price and discount stay, every rate is the one in force on that day. */
  renewed(line, changes) {
    const tax = this.record.tax(changes.date);
    const discount = line.discount && ['Senior', 'PWD', 'Athlete'].includes(line.discount.kind) ? { ...line.discount, rate: tax.senior } : line.discount;
    const { id, amounts, back, gone, voided, ...facts } = line;
    return { ...facts, nref: undefined, vatRate: tax.vat, serviceRate: tax.service, discount, ...changes };
  }

  /** A charge that takes the place of another keeps that one's rates and day, or today when that day is over. */
  instead(line, changes) {
    const { id, amounts, back, gone, voided, ...facts } = line;
    return { ...facts, date: later(line.date, this.today), ...changes };
  }

  async shorten(booking, departure) {
    const unused = booking.nights.filter((night) => night.night >= departure);
    const result = await this.act('shortenStay', { booking: booking.id, departure }, { undo: this.goingWith(unused, booking), release: unused });
    if (result) booking.nights = booking.nights.filter((night) => !unused.includes(night));
  }

  async move(booking) {
    const { chance, record } = this;
    const room = chance.one([...new Set(booking.nights.map((night) => night.room))]);
    const from = later(this.today, firstNight(booking));
    const moving = booking.nights.filter((night) => night.room === room && night.night >= from);
    // With extras no more than this fits in one step: docs/known-limits.md.
    if (moving.length === 0 || moving.length > 14) return;
    const inHouse = booking.state === 'InHouse';
    const to = this.freeRooms(moving.map((night) => night.night)).find((id) => !inHouse || (record.rooms.get(id).state === 'Clean' && !record.guestIn(id)));
    if (!to) return;
    const keepPrice = chance.is(0.5);
    const prices = this.prices[record.rooms.get(to).type];
    const plan = { nights: [], lines: [], release: moving, undo: this.goingWith(moving, booking) };
    for (const old of moving) {
      const held = { room: to, night: old.night, breakfast: old.breakfast, booking: booking.id, priceOf: keepPrice ? this.typeOfPrice(old) : undefined };
      plan.nights.push(held);
      for (const line of this.goingWith([old], booking)) {
        const next = this.renewed(line, { date: later(line.date, this.today), room: to, night_: held });
        if (!keepPrice) next.unit = { ExtraBed: prices.bed, ExtraBreakfast: prices.meal }[line.kind] ?? (old.breakfast ? prices.breakfast : prices.price);
        plan.lines.push(next);
      }
    }
    const result = await this.act('moveRoom', { booking: booking.id, fromRoom: room, toRoom: to, from, keepPrice }, plan);
    if (!result) return;
    booking.nights = [...booking.nights.filter((night) => !moving.includes(night)), ...plan.nights];
    booking.rooms = [...booking.rooms.filter((id) => id !== room), to];
    const started = inHouse && moving.map((night) => night.night).sort()[0] <= later(this.today, clockDay(this.ctx.now));
    if (started) record.rooms.get(room).state = 'Dirty';
  }

  /** The kind of room whose price a night has: another kind after a move at the old price. */
  typeOfPrice(night) {
    return night.priceOf ?? this.record.rooms.get(night.room).type;
  }

  /** Another price, breakfast or number of beds for the nights still to come in one room. */
  async change(booking) {
    const { chance, record } = this;
    const room = chance.one([...new Set(booking.nights.map((night) => night.room))]);
    const nights = booking.nights.filter((night) => night.room === room && night.night >= this.today && this.goingWith([night], booking).some((line) => line.kind === 'Room'));
    if (nights.length === 0 || (nights.some((night) => this.typeOfPrice(night) !== record.rooms.get(room).type) && !this.wants('change-after-kept-price'))) return;
    const what = chance.one(['changeRate', 'setBreakfast', 'setExtras']);
    const prices = this.prices[this.typeOfPrice(nights[0])];
    const plan = { nights: [], lines: [], release: [], undo: [] };
    const input = { booking: booking.id, room, ...this.approved };
    const price = chance.is(0.3) ? 0 : chance.from(900, 3000) * 100;
    const beds = chance.from(0, 2);
    if (what === 'changeRate') input.price = pesos(price);
    if (what === 'setBreakfast') input.on = !nights[0].breakfast;
    if (what === 'setExtras') Object.assign(input, { extraBeds: beds, extraBreakfasts: 0 });
    for (const old of nights) {
      const own = this.goingWith([old], booking);
      const main = own.find((line) => line.kind === 'Room');
      if (what === 'changeRate' && main.unit !== price) {
        plan.undo.push(main);
        plan.lines.push(this.instead(main, { unit: price }));
      }
      if (what === 'setBreakfast' && old.breakfast !== input.on) {
        const held = { ...old, id: undefined, breakfast: input.on, booking: booking.id };
        plan.release.push(old);
        plan.nights.push(held);
        plan.undo.push(...own);
        const more = (prices.breakfast - prices.price) * (input.on ? 1 : -1);
        plan.lines.push(...own.map((line) => this.instead(line, { night_: held, unit: line.unit + (line === main ? more : 0) })));
      }
      if (what !== 'setExtras') continue;
      for (const [kind, count] of [['ExtraBed', beds], ['ExtraBreakfast', 0]]) {
        const line = own.find((each) => each.kind === kind);
        if ((line?.qty ?? 0) === count * 1000) continue;
        if (line) plan.undo.push(line);
        const { vat: vatRate, service: serviceRate } = record.tax(old.night);
        // A new sale has the rates of its day, also beside a room that was charged before they changed.
        if (count > 0) plan.lines.push(line ? this.instead(line, { qty: count * 1000 }) : this.instead(main, { kind, vatRate, serviceRate, qty: count * 1000, unit: prices.bed, date: old.night, discount: BY_LAW.has(main.discount?.kind) ? main.discount : null }));
      }
    }
    if (plan.undo.length + plan.lines.length === 0 || (what === 'setBreakfast' && plan.lines.some((line) => line.unit < 0))) return;
    if (await this.act(what, input, plan)) booking.nights = [...booking.nights.filter((night) => !plan.release.includes(night)), ...plan.nights];
  }

  async addRoom(booking) {
    const { chance, record } = this;
    const nights = nightsFrom(later(this.today, firstNight(booking)), 60).filter((night) => night <= lastNight(booking)).slice(0, 10);
    const inHouse = booking.state === 'InHouse';
    const room = this.freeRooms(nights).find((id) => !inHouse || (record.rooms.get(id).state === 'Clean' && !record.guestIn(id)));
    if (!room || nights.length === 0) return;
    const prices = this.prices[record.rooms.get(room).type];
    const plan = { nights: [], lines: [] };
    const discount = this.discountFor(booking.people);
    for (const night of nights) this.planNight(plan, booking, { room, unit: prices.price, extraBeds: 0, extraBreakfasts: 0, breakfast: false }, night, discount);
    for (const night of plan.nights) night.booking = booking.id;
    const result = await this.act('addRoom', { booking: booking.id, room, from: nights[0], to: plus(nights.at(-1), 1), discount, ...this.approved }, plan);
    if (!result) return;
    booking.nights.push(...plan.nights);
    booking.rooms.push(room);
    if (chance.is(0.4) && nights.length > 1) await this.removeRoom(booking, room);
  }

  /** The last night only, so that the room is still used. */
  async removeRoom(booking, room) {
    const [last] = booking.nights.filter((night) => night.room === room).sort((a, b) => (a.night < b.night ? 1 : -1));
    const result = await this.act('removeRoom', { booking: booking.id, room, nights: [last.night], reason: 'One night less' }, { release: [last], undo: this.goingWith([last], booking) });
    if (!result) return;
    booking.nights = booking.nights.filter((night) => night !== last);
    await this.lookAtRooms(booking);
  }

  async collect(booking) {
    const owed = this.record.onAccount(booking);
    const amount = this.chance.is(0.5) ? owed : this.chance.from(1, owed);
    const [customer] = [(await this.store.get(booking.id)).data.Customer];
    await this.act('collectAccount', { customer, booking: booking.id, method: this.ids.Cash, amount: pesos(amount) }, { then: (r) => {
      this.same('collectAccount: what is left', owed - amount, cents(r.left), { booking: booking.id });
      this.keepPayment({ payment: r.payments[0] }, booking, 'OnAccount', 'Cash', amount);
    } });
  }

  async rediscount(booking, input) {
    const plan = { undo: [], lines: [] };
    const covers = BY_LAW.has(input.kind) ? ['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Restaurant'] : ['Room', 'Function'];
    for (const line of this.record.standing(booking)) {
      if (!covers.includes(line.kind) || line.closed) continue;
      const offers = this.offers(input, booking.people, line.night ?? line.date);
      if (line.discount && BY_LAW.has(line.discount.kind) !== BY_LAW.has(input.kind)) offers.push(line.discount);
      const next = this.best(this.instead(line, { discount: null }), offers);
      if (JSON.stringify(next.discount) === JSON.stringify(line.discount)) continue;
      plan.undo.push(line);
      plan.lines.push(next);
    }
    if (plan.lines.length === 0 || plan.lines.length > 45) return;
    await this.act('applyDiscount', { booking: booking.id, discount: input, lines: 'all', ...this.approved }, this.withDeductions(booking, plan));
  }

  // Other things a day brings

  async buy(booking) {
    const { chance } = this;
    const what = chance.weighted([['item', 60], ['meal', 22], ['breakfast', 8], ['deduction', 4], ['other', 6]]);
    if (what === 'item') {
      const item = chance.one(ITEMS);
      const qty = item.parts ? chance.from(1, 40) * 125 : chance.from(1, 4) * 1000;
      const discount = item.open && chance.is(0.15) ? { kind: chance.one(['Senior', 'PWD']), people: 1, entitled: 1, ids: ['ID-77'] } : null;
      const line = this.best(this.line(booking, 'Item', { unit: item.price, qty, closed: !item.open }), this.offers(discount, 1, this.today));
      return this.charge(booking, { kind: 'Item', item: this.ids[item.code], qty: qty / 1000, discount }, line);
    }
    const unit = chance.from(5000, 150000);
    if (what === 'deduction') {
      const line = this.line(booking, 'Deduction', { unit: -(unit % 20000) - 1 });
      return this.charge(booking, { kind: 'Deduction', description: 'Broken aircon', unitPrice: pesos(unit % 20000 + 1) }, deductedOver(line, this.record.standing(booking)));
    }
    const kind = { meal: 'Restaurant', breakfast: this.wants('breakfast-by-hand') ? 'ExtraBreakfast' : 'Restaurant', other: 'Other' }[what];
    return this.charge(booking, { kind, description: 'Order', unitPrice: pesos(unit) }, this.line(booking, kind, { unit }));
  }

  /** Each room that is given back counts by its own last night that had a price. */
  async lateCharge(booking) {
    const rooms = this.record.standing(booking).filter((line) => line.kind === 'Room');
    if (new Set(rooms.map((line) => line.unit)).size > 1) return;
    const last = lastNight(booking);
    const leaving = new Set(booking.nights.filter((night) => night.night === last).map((night) => night.room));
    const priced = [...leaving].map((room) => {
      const own = rooms.filter((line) => line.room === room).sort((a, b) => (a.night < b.night ? -1 : 1));
      return own.findLast((line) => line.unit > 0) ?? own.at(-1);
    });
    const input = { kind: 'LateCheckOut' };
    if (priced.includes(undefined)) return this.mistake('late check-out of a room without a price', 'addCharge', { booking: booking.id, ...input });
    await this.charge(booking, input, this.line(booking, 'LateCheckOut', { unit: share(priced.reduce((sum, line) => sum + line.unit, 0), 2) }));
  }

  extras(booking) {
    return this.record.standing(booking).filter((line) => !['Room', 'ExtraBed'].includes(line.kind));
  }

  async correct(booking) {
    const { chance } = this;
    const rooms = this.record.standing(booking).filter((line) => line.kind === 'Room');
    const line = chance.one(chance.is(0.25) ? rooms : this.extras(booking));
    if (!line || line.kind === 'Deduction') return;
    if (line.kind !== 'Room' && chance.is(0.4)) {
      await this.act('voidCharge', { line: line.id, ...this.approved }, { undo: [line] });
      return;
    }
    const unit = line.unit + chance.one([1234, 0, -100]);
    if (unit < 0) return;
    const change = { description: 'Corrected', unitPrice: pesos(unit) };
    const next = this.instead(line, { unit });
    if (chance.is(0.15)) Object.assign(change, { discount: null }, next.discount = null);
    await this.act('correctCharge', { line: line.id, change, ...this.approved }, this.withDeductions(booking, { undo: [line], lines: [next] }));
  }

  /** A night for nothing: with a charge of zero, or with its charge taken off, which somebody has to agree to when the guest leaves. */
  async gift(booking) {
    const { chance } = this;
    const line = chance.one(this.record.standing(booking).filter((one) => one.kind === 'Room' && one.night <= this.today));
    if (!line) return;
    if (chance.is(0.5)) await this.act('voidCharge', { line: line.id, ...this.approved }, { undo: [line] });
    else await this.act('correctCharge', { line: line.id, change: { unitPrice: 0 }, ...this.approved }, this.withDeductions(booking, { undo: [line], lines: [this.instead(line, { unit: 0 })] }));
  }

  async split(from, to) {
    const { chance } = this;
    const done = this.record.standing(from).filter((line) => !line.nref || line.night < this.today);
    const lines = chance.shuffled(done).slice(0, chance.from(1, 3));
    if (lines.length === 0 || from === to) return;
    await this.act('splitBill', { lines: lines.map((line) => line.id), toBooking: to.id, reason: 'Two bills' }, { undo: lines, lines: lines.map((line) => this.instead(line, { booking: to.id })) });
  }

  async block() {
    const { chance, record } = this;
    const from = plus(this.today, chance.from(0, 10));
    const nights = nightsFrom(from, chance.from(1, 5));
    const [room] = this.freeRooms(nights).filter((id) => from > this.today || !record.guestIn(id));
    if (!room) return;
    await this.act('blockRoom', { room, from, to: plus(from, nights.length), note: 'Repairs' }, { nights: nights.map((night) => ({ room, night })) });
    if (!chance.is(0.4)) return;
    const release = nights.slice(1).map((night) => ({ room, night, id: record.holder(room, night)?.id }));
    if (release.length > 0) await this.act('unblockRoom', { room, from: release[0].night }, { release: [...record.held.get(room)].filter(([night, held]) => !held.booking && night >= release[0].night).map(([night, held]) => ({ room, night, id: held.id })) });
  }

  async voidPayment(booking) {
    const { record } = this;
    const refunded = new Set(record.paymentsOf(booking).map((payment) => payment.refundOf));
    const payment = record.paymentsOf(booking).filter((p) => p.shift === this.ctx.shift && !refunded.has(p.id) && p.kind !== 'Deposit').at(-1);
    if (!payment) return;
    this.as(1);
    if (await this.act('voidPayment', { payment: payment.id, reason: 'Typed twice' })) payment.voided = true;
    this.backAtDesk();
  }

  async reopen(booking) {
    this.as(1);
    if (await this.act('reopenBooking', { booking: booking.id, reason: 'Forgot the minibar' })) {
      booking.state = 'InHouse';
      const reopenedRooms = booking.rooms;
      booking.rooms = [];
      await this.buy(booking);
      await this.leave(booking);
      booking.rooms = reopenedRooms;
    }
    this.backAtDesk();
  }

  async changeRates() {
    const { chance, record } = this;
    this.as(0);
    if (this.offset === this.changeAfter) {
      const from = plus(this.today, 10);
      const next = {
        yes: () => chance.one([{ vat: 1000, senior: 2000, service: 1000 }, { vat: 1200, senior: 2500, service: 500 }, { vat: 1300, senior: 2000, service: 0 }]),
        no: () => ({ vat: 0, senior: 2500, service: 500 }), later: () => ({ vat: 1200, senior: 2000, service: 0 }),
      }[this.vat]();
      const data = { EffectiveFrom: from, VatRegistered: next.vat > 0, VatRate: (next.vat || 1200) / 10000, PricesIncludeVat: true, SeniorRate: next.senior / 10000, PwdRate: next.senior / 10000, ServiceRate: next.service / 10000, RoomShare: 'OwnShare' };
      await saveTaxRates(this.store, { data, id: chance.id() });
      record.taxes.push({ from, ...next });
    }
    if (this.offset === this.changeAfter + 5) {
      for (const [name, prices] of Object.entries(this.prices)) {
        for (const key of Object.keys(prices)) prices[key] = share(prices[key] * 1075, 1000);
        const rate = await this.store.get(this.ids[`${name} price`]);
        await this.store.update(rate.id, { ...rate.data, RoomOnly: pesos(prices.price), WithBreakfast: pesos(prices.breakfast), ExtraBed: pesos(prices.bed), ExtraBreakfast: pesos(prices.meal) });
      }
    }
    this.backAtDesk();
  }

  async mistakes() {
    const { chance, record, ids } = this;
    const inHouse = this.inState('InHouse').filter((booking) => record.owed(booking).balance > 0);
    if (inHouse.length === 0) return;
    const booking = chance.one(inHouse);
    const { balance, deposit } = record.owed(booking);
    const [room] = booking.nights.map((night) => night.room);
    // Leaving gives up the nights to come, and with them what is owed for them
    const nothingUnused = booking.nights.every((night) => night.night < this.today || night.night === firstNight(booking));
    const stay = (more) => ({ customer: { LastName: 'Mistake' }, rooms: [{ room }], arrival: this.today, departure: plus(this.today, 1), adults: 1, ...more });
    const taken = [...record.held.get(room).keys()].filter((night) => night >= this.today).sort()[0];
    const reserved = this.inState('Reserved')[0];
    const old = [...record.payments.values()].filter((payment) => !payment.voided && !record.shifts.get(payment.shift).open && payment.kind === 'Payment').at(-1);
    const gone = record.linesOf(booking).find((line) => line.gone);
    const cash = { booking: booking.id, method: ids.Cash };
    const all = [
      taken && ['a taken night', 'book', stay({ arrival: taken, departure: plus(taken, 1) })],
      ['leaving before arriving', 'book', stay({ departure: this.today })], ['a day that is over', 'book', stay({ arrival: plus(this.today, -1) })], ['46 nights', 'book', stay({ arrival: plus(this.today, 700), departure: plus(this.today, 746) })],
      ['40 nights with extra beds', 'book', stay({ rooms: [{ room, extraBeds: 1 }], arrival: plus(this.today, 700), departure: plus(this.today, 740) })], ['a date that does not exist', 'book', stay({ departure: '2027-02-30' })],
      ['no last name', 'book', stay({ customer: {}, arrival: plus(this.today, 700), departure: plus(this.today, 701) })], ['more entitled than sharing', 'book', stay({ arrival: plus(this.today, 700), departure: plus(this.today, 701), discount: { kind: 'Senior', people: 1, entitled: 2, ids: ['1', '2'] } })],
      ['a senior without an ID', 'applyDiscount', { booking: booking.id, lines: 'all', discount: { kind: 'Senior', people: 1, entitled: 1, ids: [] } }],
      ['more than is owed', 'takePayment', { ...cash, amount: pesos(balance + 1) }], ['less cash than the amount', 'takePayment', { ...cash, amount: pesos(balance), tendered: pesos(balance - 1) }], ['an amount below zero', 'takePayment', { ...cash, amount: -5 }],
      ['an amount of nothing', 'takePayment', { ...cash, amount: 0 }], ['words for an amount', 'takePayment', { ...cash, amount: 'ten' }], ['part of a centavo', 'takePayment', { ...cash, amount: 0.005 }],
      ['a card without a reference', 'takePayment', { booking: booking.id, method: ids.Card, amount: 0.01 }], ['a deposit on credit', 'takeDeposit', { booking: booking.id, method: ids.OnCredit, amount: 100 }],
      ['more deposit than is held', 'returnDeposit', { booking: booking.id, amount: pesos(deposit + 1) }], nothingUnused && ['leaving with a balance', 'checkOut', { booking: booking.id }], nothingUnused && ['a clerk who lets a balance go', 'checkOut', { booking: booking.id, balanceNote: 'Later' }],
      ['cancelling a guest who is here', 'cancelBooking', { booking: booking.id, reason: 'No' }], ['checking in twice', 'checkIn', { booking: booking.id }], ['no quantity', 'addCharge', { booking: booking.id, kind: 'Item', item: ids.WATER, qty: 0 }],
      ['a price below zero', 'addCharge', { booking: booking.id, kind: 'Restaurant', unitPrice: -10 }], ['a second shift on the drawer', 'openShift', { drawer: 'Front', openingCash: 0 }],
      record.shifts.get(this.ctx.shift).cashier === this.users.indexOf(this.ctx.user) && ['a second shift of the same person', 'openShift', { drawer: 'Back', openingCash: 0 }],
      ['a room that is not there', 'setRoomState', { room: ids.tax, state: 'Clean' }], ['a room taken for repairs', 'blockRoom', { room, from: this.today, to: plus(this.today, 60) }],
      deposit > 0 && ['a deposit given back that nobody approved', 'returnDeposit', { booking: booking.id, amount: 0.01, reference: 'x' }], ['a deduction nobody approved', 'addCharge', { booking: booking.id, kind: 'Deduction', description: 'Sorry', unitPrice: 100 }], old && ['a refund nobody approved', 'refundPayment', { payment: old.id, amount: 0.01, reason: 'x' }],
      ['a low price nobody approved', 'addCharge', { booking: booking.id, kind: 'Item', item: ids.WATER, unitPrice: 1 }], ['an approval by a clerk', 'addCharge', { booking: booking.id, kind: 'Deduction', description: 'Sorry', unitPrice: 100, approvedBy: ids['Dan Lim'] }],
      gone && ['a charge voided twice', 'voidCharge', { line: gone.id, ...this.approved }], old && ['a payment of a closed shift', 'voidPayment', { payment: old.id, reason: 'Late' }],
      old && ['more than was paid', 'refundPayment', { payment: old.id, amount: pesos(old.amount + 1), ...this.approved }], reserved && ['leaving before checking in', 'checkOut', { booking: reserved.id }],
    ].filter(Boolean);
    if (old && record.left(old) > 0 && this.ctx.user.role === 'Front desk' && chance.is(0.2)) await this.forgeries(old);
    if (chance.is(0.2)) {
      this.asAnother(record.shifts.get(this.ctx.shift).cashier);
      await this.mistake('paying into the drawer of another clerk', 'takePayment', { ...cash, amount: pesos(balance) });
      this.backAtDesk();
    }
    for (const [what, name, input] of chance.shuffled(all).slice(0, 5)) {
      if (what === 'a room taken for repairs' && record.isFree(room, nightsFrom(this.today, 60))) continue;
      if (this.wants(what)) await this.mistake(what, name, input);
    }
  }

  // One day

  async day() {
    this.ctx.businessDate = plus(this.start, this.offset);
    this.at('06:30');
    this.asClerk();
    await this.openShift();
    if (this.today.endsWith('-01')) await this.closeBooks();
    if ([this.changeAfter, this.changeAfter + 5].includes(this.offset)) await this.changeRates();
    const shifts = this.chance.from(2, 3);
    await this.morning();
    await this.changeShift('14:00');
    await this.afternoon();
    if (shifts === 3) await this.changeShift('22:00');
    await this.night();
    this.at('05:30', 1);
    await this.closeShift();
    await this.timed('checks', () => this.checkDay());
    this.offset++;
  }

  async morning() {
    const { chance, record } = this;
    for (const booking of this.inState('Reserved').filter((b) => b.arrival < this.today)) {
      const over = lastNight(booking) < this.today;
      if (over || chance.is(0.7) || !this.wants('late-arrival')) await this.end(booking, 'markNoShow', 'Did not come');
      else await this.checkIn(booking);
    }
    this.at('10:15');
    for (const booking of this.inState('InHouse')) {
      const due = plus(lastNight(booking), 1);
      if (due < this.today) await this.overdue(booking);
      else if (due === this.today) await this.due(booking);
      else if (chance.is(0.03)) await this.leave(booking);
    }
    this.at('12:30');
    for (const [id, room] of record.rooms) if (room.state === 'Dirty' && chance.is(0.9)) await this.clean(id);
    await this.mistakes();
  }

  async due(booking) {
    const { chance } = this;
    if (chance.is(0.06)) await this.extend(booking, chance.from(1, 3));
    if (lastNight(booking) >= this.today) return;
    if (chance.is(0.03) && this.wants('overstay')) return;
    if (chance.is(0.06)) await this.rediscount(booking, { kind: chance.one(['Senior', 'PWD']), people: booking.people, entitled: 1, ids: ['ID-LATE'] });
    else if (chance.is(0.02)) await this.rediscount(booking, { kind: 'Promo', percentOff: 20 });
    if (chance.is(0.08)) await this.lateCharge(booking);
    if (chance.is(0.02)) {
      this.as(1);
      await this.leave(booking, { note: 'The company will pay' });
      this.backAtDesk();
      return;
    }
    await this.leave(booking);
  }

  /** The nights are over and the guest is still here: they stay on, or they leave a day late. */
  async overdue(booking) {
    if (this.chance.is(0.5) && this.wants('late-extension')) await this.extend(booking, 2);
    if (lastNight(booking) < this.today) await this.leave(booking);
  }

  async afternoon() {
    const { chance, pace, record } = this;
    for (const booking of this.inState('Reserved').filter((b) => b.arrival === this.today)) if (!chance.is(0.06)) await this.checkIn(booking);
    this.at('15:20');
    const wish = () => chance.weighted([[1, 38], [2, 30], [3, 15], [4, 7], [5, 5], [7, 3], [12, 1.5], [24, 0.5]]);
    for (let n = chance.from(2, 7) * pace; n > 0; n--) await this.book({ arrival: this.today, count: wish(), now: true, source: 'WalkIn' });
    for (let n = chance.from(4, 9) * pace; n > 0; n--) await this.book({ arrival: plus(this.today, chance.from(0, 25)), count: wish(), now: false, source: chance.weighted([['Phone', 5], ['Online', 5], ['Agent', 2]]) });
    for (const booking of this.inState('Reserved')) {
      if (chance.is(0.008)) await this.end(booking, 'cancelBooking', 'Plans changed');
      else if (chance.is(0.004)) await this.move(booking);
      else if (chance.is(0.004)) await this.deposit(booking, chance.from(3, 30) * 10000);
      else if (chance.is(0.003) && booking.nights.length > 1 && firstNight(booking) < lastNight(booking)) await this.shorten(booking, lastNight(booking));
    }
    this.at('18:45');
    for (const booking of this.inState('InHouse')) {
      if (chance.is(0.3)) await this.buy(booking);
      if (chance.is(0.04)) await this.move(booking);
      if (chance.is(0.05)) await this.correct(booking);
      if (chance.is(0.03)) await this.change(booking);
      if (chance.is(0.03) && this.wants('free-night')) await this.gift(booking);
      if (chance.is(0.01)) await this.addRoom(booking);
      if (chance.is(0.04)) await this.deposit(booking, chance.from(3, 30) * 10000);
      if (chance.is(0.03) && this.wants('split')) await this.split(booking, chance.one(this.inState('InHouse')));
      if (chance.is(0.02) && lastNight(booking) > this.today && firstNight(booking) < lastNight(booking)) await this.shorten(booking, lastNight(booking));
      if (chance.is(0.03)) await this.extend(booking, chance.from(1, 2));
      const { balance } = record.owed(booking);
      if (balance > 1 && chance.is(0.25)) await this.pay(booking, chance.is(0.5) ? balance : chance.from(1, balance));
      if (chance.is(0.03)) await this.voidPayment(booking);
    }
    if (chance.is(0.25)) await this.block();
    await this.mistakes();
    if (chance.is(0.4) && this.wants('second-desk')) await this.secondDesk();
  }

  async night() {
    const { chance, record } = this;
    for (const booking of this.inState('CheckedOut').slice(-40)) if (booking.left === this.today && chance.is(0.02)) await this.reopen(booking);
    this.at('00:40', 1);
    for (const booking of chance.shuffled(this.inState('InHouse')).slice(0, 3)) {
      const { balance } = record.owed(booking);
      if (balance > 0) await this.pay(booking, balance);
    }
    if (chance.is(0.3)) await this.book({ arrival: this.today, count: 1, now: true, source: 'WalkIn' });
    if (chance.is(0.15)) {
      const booking = chance.one(this.inState('InHouse'));
      if (booking) await this.leave(booking);
    }
    for (const booking of this.inState('CheckedOut')) {
      const { balance } = record.owed(booking);
      if (balance > 0 && chance.is(0.1)) await this.pay(booking, balance);
      if (record.onAccount(booking) > 0 && chance.is(0.1)) await this.collect(booking);
    }
  }

  // The checks at the end of a day

  async checkDay() {
    await this.checkBills();
    await this.checkNights();
    const day = await this.checkReport();
    await this.checkBooks();
    if (this.offset % this.ledgerEvery === 0) await this.checkLedger();
    this.record.days.set(this.today, day);
    await this.checkOldDays();
    if (plus(this.today, 1).slice(0, 7) !== this.today.slice(0, 7)) await this.timed('checks at the end of a month', () => this.checkMonth());
  }

  async checkBills() {
    const { record } = this;
    this.seenMoney ??= new Map();
    for (const booking of record.bookings.values()) {
      const mark = JSON.stringify([booking.lines.length, booking.payments.length, record.owed(booking), booking.state, booking.nights.length]);
      if (this.seenMoney.get(booking.id) === mark) continue;
      this.seenMoney.set(booking.id, mark);
      const { totals, booking: shown } = await this.timed('report bill', () => reports.bill(this.store, { booking: booking.id }));
      const { charges, paid, refunded, deposit, balance } = record.owed(booking);
      const expected = { gross: charges.gross, lessVat: charges.lessVat, charges: charges.total, statutoryDiscount: charges.lawOff, otherDiscount: charges.ownOff, vatable: charges.vatable, outsideVat: charges.outside, vat: charges.vat, exempt: charges.exempt, serviceCharge: charges.service, paid, refunded, depositHeld: deposit, balance };
      this.same('bill: totals', expected, Object.fromEntries(Object.keys(expected).map((key) => [key, cents(totals[key])])), { booking: booking.id });
      this.same('bill: state and nights', [booking.state, booking.nights.length], [shown.state, shown.nights], { booking: booking.id });
    }
  }

  /** Every held night once, and exactly the nights the record has. */
  async checkNights() {
    const found = (await this.store.list('roomNight', { state: 'Held' })).map(({ id, data }) => `${data.Room} ${data.Night} ${id}`).sort();
    const places = new Set(found.map((text) => text.slice(0, 47)));
    if (places.size !== found.length) this.differs('a room-night is held twice', `${found.length} held, ${places.size} different`);
    const expected = [...this.record.held].flatMap(([room, nights]) => [...nights].map(([night, held]) => `${room} ${night} ${held.id}`)).sort();
    if (expected.join() !== found.join()) this.differs('held nights', `expected ${expected.length} found ${found.length}, first ${expected.find((text, i) => text !== found[i])}`);
  }

  expectedReport() {
    const { record, today } = this;
    const shifts = [...record.shifts.values()].filter((shift) => shift.date === today);
    const payments = shifts.flatMap(record.inShift);
    const cash = payments.filter((payment) => payment.means === 'Cash');
    const of = (rows, wanted) => sum(rows.filter(wanted), (payment) => payment.amount);
    const [cashIn, cashOut] = [of(cash, (p) => !PAID_OUT.has(p.kind)), of(cash, (p) => PAID_OUT.has(p.kind))];
    const drawers = [...new Set(shifts.map((shift) => shift.drawer))].map((drawer) => shifts.filter((shift) => shift.drawer === drawer));
    const opening = sum(drawers, (all) => all[0].opening);
    const counted = sum(drawers, (all) => all.at(-1).counted);
    // What the next shift opened with, less what the last one counted: put in, or taken out, between them.
    const between = sum(drawers, (all) => sum(all.slice(1), (shift) => shift.opening) - sum(all.slice(0, -1), (shift) => shift.counted));
    const lines = record.dated(today);
    const rooms = lines.filter((line) => line.kind === 'Room');
    const revenue = sum(rooms, ({ amounts }) => amounts.vatable + amounts.exempt + amounts.vat);
    const nights = sum(rooms, (line) => line.qty) / 1000;
    const held = [...record.held.values()].map((of_) => of_.get(today)).filter(Boolean);
    const occupied = held.filter((night) => night.booking && record.bookings.get(night.booking).arrived).length;
    const vat = added(lines);
    const byKind = Object.fromEntries([...new Set(lines.map((line) => line.kind))].sort().map((kind) => {
      const all = lines.filter((line) => line.kind === kind);
      const { gross, lawOff, ownOff, vat: tax, service, total } = added(all);
      return [kind, [all.length, gross, lawOff, ownOff, tax, service, total]];
    }));
    return {
      shifts: shifts.length, openingCash: opening, cashIn, cashOut, expectedCash: opening + cashIn - cashOut + between, countedCash: counted, overShort: counted - opening - cashIn + cashOut - between,
      refunds: of(payments, (p) => p.kind === 'Refund'), deposits: ['Deposit', 'DepositUse', 'DepositReturn'].map((kind) => of(payments, (p) => p.kind === kind)),
      byMeans: Object.fromEntries(Object.keys(MEANS).filter((means) => payments.some((p) => p.means === means)).sort().map((means) => [means, sum(payments.filter((p) => p.means === means), signed)])),
      payments: payments.map((payment) => payment.id).sort(), chargesByKind: byKind,
      vat: [vat.vatable, vat.vat, vat.exempt, vat.lessVat, vat.lawOff, vat.service, vat.outside, vat.total],
      rooms: { total: 40, blocked: held.filter((night) => !night.booking).length, occupied, occupancy: share(occupied * 10000, 40) }, nightsSold: nights, revenue, averageRate: nights > 0 ? share(revenue, nights) : 0,
    };
  }

  expectedLists() {
    const { record, today } = this;
    const all = [...record.bookings.values()];
    const ids = (wanted) => all.filter(wanted).map((booking) => booking.id).sort();
    return {
      arrivals: ids((b) => b.arrival === today && !['Cancelled', 'NoShow'].includes(b.state)),
      departures: ids((b) => b.leftClock === today || ((b.state === 'InHouse' || b.leftClock > today) && plus(lastNight(b), 1) <= today)),
      inHouse: ids((b) => b.state === 'InHouse' || (b.left === today && b.leftClock > today)),
    };
  }

  async checkReport() {
    const report = await this.timed('report dayReport', () => reports.dayReport(this.store, { date: this.today }, this.ctx));
    const shown = shape(report);
    for (const [key, value] of Object.entries(this.expectedReport())) this.same(`day report: ${key}`, value, shown[key]);
    const lists = this.expectedLists();
    for (const key of Object.keys(lists)) if (this.wants(`list-${key}`)) this.sameBookings(`day report: list of ${key}`, lists[key], shown[key]);
    for (const row of report.inHouse) this.same('day report: balance in the list of guests in house', this.record.owed(this.record.bookings.get(row.id)).balance, cents(row.balance), { booking: row.id });
    return shown;
  }

  expectedJournal() {
    const { record, today } = this;
    const entry = {};
    const add = (code, amount) => { entry[code] = (entry[code] ?? 0) + amount; };
    for (const { kind, amounts, discount } of record.dated(today)) {
      const off = NO_VAT_FOR.has(discount?.kind) ? amounts.lawOff : 0;
      add(CODES.guestLedger, amounts.total);
      add(['Room', 'ExtraBed', 'LateCheckOut'].includes(kind) ? CODES.roomIncome : ['ExtraBreakfast', 'Restaurant'].includes(kind) ? CODES.foodIncome : CODES.otherIncome, -(amounts.vatable + amounts.exempt + off));
      add(CODES.seniorDiscount, off);
      add(CODES.outputVat, -amounts.vat);
      add(CODES.serviceChargePayable, -amounts.service);
    }
    for (const shift of [...record.shifts.values()].filter((each) => each.date === today)) {
      for (const payment of record.inShift(shift)) {
        add(MEANS[payment.means], signed(payment));
        add({ Deposit: CODES.depositsHeld, DepositReturn: CODES.depositsHeld, OnAccount: CODES.receivable }[payment.kind] ?? CODES.guestLedger, -signed(payment));
      }
      add(CODES.cash, shift.counted - shift.closing);
      add(CODES.overShort, shift.closing - shift.counted);
    }
    return Object.fromEntries(Object.entries(entry).filter(([, amount]) => amount !== 0).sort());
  }

  async checkBooks() {
    const { record, today } = this;
    this.as(0);
    const result = await this.act('postDay', { date: today });
    const again = await this.timed('postDay again', () => commands.postDay(this.store, { date: today }, this.ctx));
    this.same('posting a day twice posts something', 0, again.steps.length);
    const journals = await this.store.list('journal', { where: { BusinessDate: today } });
    const lines = journals.flatMap((journal) => journal.data.Lines);
    if (result) this.same('journal: debits equal credits', sum(lines, (line) => cents(line.Debit)), sum(lines, (line) => cents(line.Credit)));
    const found = {};
    for (const line of lines) found[line.Account] = (found[line.Account] ?? 0) + cents(line.Debit) - cents(line.Credit);
    const own = this.expectedJournal();
    const month = record.monthly.get(today.slice(0, 7)) ?? {};
    for (const [account, amount] of Object.entries(own)) month[account] = (month[account] ?? 0) + amount;
    record.monthly.set(today.slice(0, 7), month);
    this.same('journal: amounts by account', own, Object.fromEntries(Object.entries(found).filter(([, amount]) => amount !== 0).sort()));
    for (const [account, amount] of Object.entries(found)) record.journal.set(account, (record.journal.get(account) ?? 0) + amount);
  }

  /** What guests owe and what is held for them: the record, the report and the books must say the same. */
  async checkLedger() {
    const { record, today } = this;
    // Too much to read ends no year: the bills and the books are still compared.
    const ledger = await this.timed('report guestLedger', () => reports.guestLedger(this.store, { date: today }, this.ctx)).catch((error) => { if (error.cutOff) return null; throw error; });
    if (!ledger) return this.differs('guest ledger: too much to read', `day ${this.offset}`);
    let [balance, deposit] = [0, 0];
    for (const booking of record.bookings.values()) {
      const owed = record.owed(booking);
      balance += owed.balance - sum(record.posted(booking).filter((line) => line.date > today), (line) => line.amounts.total);
      deposit += owed.deposit;
    }
    this.same('guest ledger: totals', [balance, deposit], [cents(ledger.totals.balance), cents(ledger.totals.depositHeld)]);
    this.same('guest ledger: equals the books', [balance, deposit], [record.journal.get(CODES.guestLedger) ?? 0, -(record.journal.get(CODES.depositsHeld) ?? 0)]);
    return this.same('guest ledger: ages add up', cents(ledger.totals.balance), sum(ledger.ages, (age) => cents(age.balance)));
  }

  async checkOldDays() {
    const days = [...this.record.days.keys()];
    const looked = new Set([days.at(-2), this.chance.one(days.slice(-10)), this.chance.one(days)].filter((day) => day && day !== this.today).slice(0, this.lookBack));
    for (const day of looked) await this.checkOldDay(day);
  }

  async checkOldDay(day) {
    const now = shape(await this.timed('report dayReport, old day', () => reports.dayReport(this.store, { date: day }, this.ctx)));
    const then = this.record.days.get(day);
    for (const key of Object.keys(then)) {
      if (!this.wants(`old-${key}`)) continue;
      const compare = LISTS.includes(key) ? this.sameBookings : this.same;
      compare.call(this, `an old day changed: ${key}`, then[key], now[key], { day });
    }
    this.same('an old day wants posting again', 0, (await commands.postDay(this.store, { date: day }, this.ctx)).steps.length, { day });
  }

  async checkMonth() {
    const { record, today } = this;
    const from = later(`${today.slice(0, 7)}-01`, this.start);
    const days = [...record.days].filter(([day]) => day >= from);
    for (const [day] of days) await this.checkOldDay(day);
    const lines = days.flatMap(([day]) => record.dated(day));
    const range = { from, to: today };
    const [revenue, sales, discounts, commission] = await this.timed('month reports', () => Promise.all([
      reports.roomRevenue(this.store, range), reports.salesByKind(this.store, range), reports.discountRegister(this.store, range), reports.agentCommission(this.store, range),
    ]));
    const total = added(lines);
    this.same('month: nights and revenue are the sum of the days', [sum(days, ([, d]) => d.nightsSold), sum(days, ([, d]) => d.revenue)], [revenue.nightsSold, cents(revenue.revenue)]);
    this.same('month: rooms add up', revenue.nightsSold, sum(revenue.byRoom, (row) => row.nightsSold));
    this.same('month: sales', [total.gross, total.lawOff, total.ownOff, total.vatable, total.vat, total.exempt, total.outside, total.service, total.total],
      ['gross', 'statutoryDiscount', 'otherDiscount', 'vatable', 'vat', 'exempt', 'outsideVat', 'serviceCharge', 'total'].map((key) => cents(sales.totals[key])));
    this.same('month: sales are the sum of the days', sum(days, ([, d]) => d.vat.at(-1)), cents(sales.totals.total));
    const off = lines.filter((line) => line.discount);
    this.same('month: discount register', [off.length, sum(off, (line) => line.amounts.lawOff + line.amounts.ownOff), sum(off, (line) => line.amounts.lessVat)],
      [discounts.rows.length, sum(discounts.rows, (row) => cents(row.discount)), sum(discounts.rows, (row) => cents(row.lessVat))]);
    const came = [...record.bookings.values()].filter((b) => b.source === 'Agent' && b.arrival >= from && b.arrival <= today && ['InHouse', 'CheckedOut'].includes(b.state));
    this.same('month: commission of agents', [came.length, sum(came, (b) => share(record.owed(b).charges.total * 75, 1000) + 5000)], [commission.rows.length, cents(commission.total)]);
  }

  // Closing the books

  /** On the first of a month the owner closes the month before it, and on 1 January the year first. */
  async closeBooks() {
    const { record, today } = this;
    const period = plus(today, -1).slice(0, 7);
    if (!today.endsWith('-01') || !record.monthly.has(period) || record.counts[`closed ${period}`]) return;
    this.as(0);
    const to = plus(today, -1);
    await this.checkClosedMonth(period, to);
    if (period.endsWith('-12')) await this.closeOldYear(period.slice(0, 4), to);
    if (await this.act('closeMonth', { period })) record.counts[`closed ${period}`] = 1;
    const entry = { date: today, description: 'Bank charge', lines: [{ account: CODES.overShort, debit: 10 }, { account: CODES.cash, credit: 10 }] };
    await commands.postEntry(this.store, entry, this.ctx);
    await this.mistake('an entry in a closed month', 'postEntry', { ...entry, date: to });
    await this.mistake('closing a month twice', 'closeMonth', { period });
    await this.checkOldDay(to);
    if (this.ctx.shift) this.backAtDesk();
  }

  /** The morning after the last day, before anybody opens a shift. */
  async lastClosing() {
    this.ctx.businessDate = plus(this.start, this.offset);
    this.at('06:20');
    this.ctx.shift = null;
    await this.closeBooks();
  }

  /** The reports of a month against the amounts by account that the record has for each of its days. */
  async checkClosedMonth(period, to) {
    const own = this.record.monthly.get(period);
    const range = { from: `${period}-01`, to };
    const [trial, income, vat] = await this.timed('books of a month', () => Promise.all([
      bookReports.trialBalance(this.store, range), bookReports.incomeStatement(this.store, range), bookReports.vatSummary(this.store, range),
    ]));
    if (trial.capped) this.differs('books: capped', period);
    this.same('month in the books: trial balance', sorted(own), sorted(Object.fromEntries(trial.rows.map((row) => [row.code, cents(row.debits) - cents(row.credits)]))), { period });
    this.same('month in the books: net income', earned(own), cents(income.netIncome), { period });
    this.same('month in the books: VAT', -(own[CODES.outputVat] ?? 0), cents(vat.outputVat), { period });
    this.same('month in the books: balanced', true, trial.balanced, { period });
  }

  async closeOldYear(year, to) {
    const { record } = this;
    const all = {};
    for (const [period, own] of record.monthly) if (period.startsWith(year)) for (const [account, amount] of Object.entries(own)) all[account] = (all[account] ?? 0) + amount;
    const range = { from: `${year}-01-01`, to };
    const before = await bookReports.incomeStatement(this.store, range);
    this.same('year: net income', earned(all), cents(before.netIncome));
    const result = await this.act('closeYear', { year });
    if (!result) return;
    this.same('year: net income of the closing', earned(all), cents(result.netIncome));
    await this.mistake('closing a year twice', 'closeYear', { year });
    this.same('year: the closing stays out of the income statement', before, await bookReports.incomeStatement(this.store, range));
    const sheet = await bookReports.balanceSheet(this.store, { to });
    this.same('year: balance sheet', [true, 0, earned(all)], [sheet.balanced, cents(sheet.currentEarnings), cents(sheet.equity.total)]);
    for (const day of record.days.keys()) await this.checkOldDay(day);
  }

  // Going on later

  async save(path) {
    const { seed, start, ledgerEvery, lookBack, changeAfter, pace, vat, offset, ids, prices, customers, commandsRun, findings, seenMoney, times } = this;
    const { bookings, limits, lines, payments, shifts, held, rooms, linesOn, taxes, journal, monthly, days, counts } = this.record;
    const state = { options: { seed, start, ledgerEvery, lookBack, changeAfter, pace, vat, skip: [...this.skip] }, chance: this.chance.state, offset, ids, prices, customers, commandsRun, findings, seenMoney, times,
      record: { bookings, limits, lines, payments, shifts, held, rooms, linesOn, taxes, journal, monthly, days, counts }, store: await this.store.exportAll() };
    writeFileSync(path, serialize(state));
  }

  static async load(path) {
    const { options, chance, record, store, ...rest } = deserialize(readFileSync(path));
    const simulation = new Simulation(options);
    simulation.#makeStore();
    await simulation.store.importAll(store);
    Object.assign(simulation, rest);
    Object.assign(simulation.record, record);
    simulation.chance = new Chance(chance);
    return simulation;
  }
}

const sorted = (amounts) => Object.fromEntries(Object.entries(amounts).filter(([, amount]) => amount !== 0).sort());
/** Income less expenses: every account but those of what the business has and owes, which start with 1, 2 and 3. */
const earned = (amounts) => 0 - sum(Object.entries(amounts).filter(([account]) => account >= '4'), ([, amount]) => amount);
const LISTS = ['arrivals', 'departures', 'inHouse'];
const clockDay = (now) => new Date(now.getTime() + 8 * 3600000).toISOString().slice(0, 10);
const wordsOf = (error) => error.message.replace(/PHP [\d,.]+/g, 'PHP #').replace(/\d+ [A-Z][a-z]{2}/g, 'DAY').replace(/\d+/g, '#').slice(0, 110);

function fits(step, line) {
  const { data } = step;
  const fitting = data.Booking === line.booking && data.Kind === line.kind && data.BusinessDate === line.date && (data.Night ?? null) === (line.night ?? null) && (data.Room ?? null) === (line.room ?? null)
    && Math.round(data.Qty * 1000) === line.qty && cents(data.UnitPrice) === line.unit;
  return fitting;
}

/** A day report as plain centavos and ids, to compare now and again later. */
function shape(report) {
  const ids = (rows) => rows.map((row) => row.id).sort();
  return {
    shifts: report.shifts.length, ...Object.fromEntries(['openingCash', 'cashIn', 'cashOut', 'expectedCash', 'countedCash', 'overShort', 'refunds'].map((key) => [key, cents(report[key])])),
    deposits: [report.deposits.taken, report.deposits.used, report.deposits.returned].map(cents), byMeans: Object.fromEntries(report.byMeans.map((row) => [row.means, cents(row.net)]).sort()),
    payments: ids(report.payments),
    chargesByKind: Object.fromEntries(report.chargesByKind.map((row) => [row.kind, [row.count, ...['gross', 'statutoryDiscount', 'otherDiscount', 'vat', 'serviceCharge', 'total'].map((key) => cents(row[key]))]]).sort()),
    vat: ['vatable', 'vat', 'exempt', 'lessVat', 'statutoryDiscount', 'serviceCharge', 'outsideVat', 'total'].map((key) => cents(report.vat[key])),
    rooms: { total: report.rooms.total, blocked: report.rooms.blocked, occupied: report.rooms.occupied, occupancy: Math.round(report.rooms.occupancy * 10000) },
    nightsSold: report.rooms.nightsSold, revenue: cents(report.rooms.revenue), averageRate: cents(report.rooms.averageRate),
    arrivals: ids(report.arrivals), departures: ids(report.departures), inHouse: ids(report.inHouse),
  };
}

/** Runs whole days until the count is reached, or the time is up. Gives the simulation. */
export async function simulate({ days = 30, seconds = Infinity, state = null, ...options } = {}) {
  const file = state && join(state, `seed-${options.seed}.bin`);
  const simulation = file && existsSync(file) ? await Simulation.load(file) : await new Simulation(options).open();
  const until = performance.now() + seconds * 1000;
  while (simulation.offset < days && performance.now() < until) {
    try {
      await simulation.day();
    } catch (error) {
      simulation.differs(`stopped: ${error.message.slice(0, 80)}`, error.stack);
      break;
    }
  }
  if (simulation.offset === days) await simulation.lastClosing().catch((error) => simulation.differs(`stopped: ${error.message.slice(0, 80)}`, error.stack));
  if (file) {
    mkdirSync(state, { recursive: true });
    await simulation.save(file);
  }
  return simulation;
}

// --- The command line -------------------------------------------------------------------------------

function print(simulation, { profile, full }) {
  const { seed, offset, record, findings, commandsRun, times } = simulation;
  console.log(`seed ${seed}: ${offset} days, ${commandsRun} commands, ${record.counts.refused ?? 0} mistakes refused, ${record.bookings.size} bookings, ${record.lines.size} charges, ${record.payments.size} payments, ${findings.size} kinds of difference`);
  for (const { kind, count, day, date, detail, extra } of findings.values()) {
    console.log(`  DIFFERENCE ${kind} (${count} times; first with seed ${seed} on day ${day}, ${date})\n    ${detail.slice(0, full ? 5000 : 420)}${extra ? `\n    ${JSON.stringify(extra).slice(0, full ? 5000 : 420)}` : ''}`);
  }
  if (!profile) return;
  console.log(`  commands: ${JSON.stringify(record.counts)}`);
  for (const [name, { ms, calls }] of [...times].sort((a, b) => b[1].ms - a[1].ms)) console.log(`  ${(ms / 1000).toFixed(1).padStart(7)} s ${String(calls).padStart(6)} calls ${(ms / calls).toFixed(1).padStart(8)} ms each  ${name}`);
}

async function main(args) {
  const option = (name, otherwise) => (args.includes(name) ? args[args.indexOf(name) + 1] : otherwise);
  const seeds = option('--seeds')?.split(',');
  if (seeds) {
    const others = args.filter((_, i) => args[i] !== '--seeds' && args[i - 1] !== '--seeds');
    const codes = await Promise.all(seeds.map((seed) => new Promise((resolve) => {
      spawn(process.execPath, [fileURLToPath(import.meta.url), ...others, '--seed', seed], { stdio: 'inherit' }).on('exit', resolve);
    })));
    process.exitCode = codes.some((code) => code !== 0) ? 1 : 0;
    return;
  }
  const simulation = await simulate({
    seed: Number(option('--seed', 1)), days: Number(option('--days', 365)), seconds: Number(option('--seconds', Infinity)), state: option('--state', null), start: option('--start', '2026-01-01'),
    skip: option('--skip', '').split(',').filter(Boolean), ledgerEvery: Number(option('--ledger-every', 1)), lookBack: Number(option('--look-back', 3)), changeAfter: Number(option('--change-after', 160)), pace: Number(option('--pace', 1)), vat: option('--vat', 'yes'),
  });
  print(simulation, { profile: args.includes('--profile'), full: args.includes('--full') });
  process.exitCode = simulation.findings.size > 0 ? 1 : 0;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) await main(process.argv.slice(2));
