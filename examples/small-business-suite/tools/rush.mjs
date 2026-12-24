#!/usr/bin/env node
// Many clerks press Save at the same moment, against a real server that runs the hotel package. It looks for bugs: rooms sold
// twice, half-saved bookings, money counted twice, gaps in the numbers, and refusals that a clerk cannot act on.
//
//   node tools/build-package.mjs
//   (start a server with the settings in package/dist/self-transitions.example.txt)
//   SUITE_PASSWORD=... node tools/rush.mjs --url http://127.0.0.1:5160 [--as clerk|owner|admin] [--seed 1] [--clerks 200] [--crowd 50] [--only pay,refund]
//
// It makes its own rooms and bookings each time, so it can run again on the same server.

import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { ApiStore } from '../web/engine/api-store.mjs';
import { CommandError } from '../web/engine/errors.mjs';
import { run } from '../web/engine/run.mjs';
import * as commands from '../web/parts/hotel/commands.mjs';
import { bill, shiftReport } from '../web/parts/hotel/reports.mjs';
import { prepareServer } from './compare-with-server.mjs';

const packageDocument = JSON.parse(readFileSync(new URL('../package/dist/hotel.json', import.meta.url), 'utf8'));
const DAY = 86_400_000;
const dateOf = (time) => new Date(time + 8 * 3_600_000).toISOString().slice(0, 10);
const plus = (day, count) => dateOf(Date.parse(`${day}T00:00:00+08:00`) + count * DAY);
const cents = (amount) => Math.round(amount * 100);
const sum = (rows, amount) => rows.reduce((total, row) => total + amount(row), 0);
const PRICE = 112000;
const REFUSALS = new Set([400, 409, 422]);
const TECHNICAL = /^The rule '|moves \w+ to \w+|answered \d|exception|concurren|undefined|\bnull\b|unexpected|constraint|stream|steps\[|[0-9a-f]{8}-[0-9a-f]{4}/i;

function chance(seed) {
  let state = seed;
  return (from, to) => {
    state = (state * 1_103_515_245 + 12_345) % 2_147_483_648;
    return from + Math.floor((state / 2_147_483_648) * (to - from + 1));
  };
}

export class Rush {
  findings = [];
  reports = [];
  requests = 0;

  constructor({ baseUrl, password, username = 'admin', as = 'clerk', seed = 1, clerks = 200, crowd = 50 }) {
    Object.assign(this, { baseUrl, password, username, as, clerks, crowd, pick: chance(seed), today: dateOf(Date.now()), mark: randomUUID().slice(0, 6), ids: {} });
  }

  // Set-up

  async start() {
    const { baseUrl, password, username } = this;
    const { Owner, Supervisor, 'Front desk': desk } = await prepareServer({ baseUrl, packageDocument, roles: ['Owner', 'Supervisor', 'Front desk'], username, password });
    const admin = new ApiStore({ baseUrl, packageDocument });
    await admin.login(username, password);
    Object.assign(this, { owner: Owner, supervisor: Supervisor, crew: { owner: Owner, clerk: desk, admin }[this.as] });
    await this.#settings();
    this.shift = (await this.do('openShift', { drawer: `Front ${this.mark}`, openingCash: 1000, cashier: this.ids['Front desk'] }, { store: this.crew })).shift;
  }

  async #settings() {
    const { owner, ids, mark } = this;
    const steps = [];
    const add = (name, contentType, data) => {
      ids[name] = randomUUID();
      steps.push({ op: 'create', contentType, id: ids[name], data });
    };
    if ((await owner.list('taxSetting')).length === 0) add('tax', 'taxSetting', { EffectiveFrom: '2024-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' });
    const methods = await owner.list('payMethod');
    for (const kind of ['Cash', 'FromDeposit']) {
      const known = methods.find((method) => method.data.Kind === kind);
      if (known) ids[kind] = known.id;
      else add(kind, 'payMethod', { Name: kind, Kind: kind });
    }
    add('Supervisor', 'staff', { Name: `Sol ${mark}`, Position: 'Supervisor', UserId: this.supervisor.user.id });
    add('Front desk', 'staff', { Name: `Dan ${mark}`, Position: 'Front desk', UserId: this.crew.user.id });
    add('type', 'roomType', { Name: `Standard ${mark}`, Use: 'Guest', Capacity: 2 });
    add('rate', 'roomRate', { RoomType: ids.type, Name: 'Normal', RoomOnly: PRICE / 100, WithBreakfast: PRICE / 100 + 200, DefaultFor: ids.type });
    this.rooms = Array.from({ length: 40 }, (_, i) => {
      add(`room${i}`, 'room', { Code: `${mark}-${i + 1}`, RoomType: ids.type });
      return ids[`room${i}`];
    });
    await owner.batch(steps, { key: randomUUID() });
  }

  /** Each clerk works on a device of their own: another store object on the same sign-in. */
  device(store = this.crew) {
    const counting = (...args) => {
      this.requests += 1;
      return fetch(...args);
    };
    const own = new ApiStore({ baseUrl: this.baseUrl, packageDocument, fetch: counting, timeoutMs: 120_000 });
    own.resume(store.session);
    return own;
  }

  ctx(store, shift) {
    const role = store.user.roles[0];
    return { now: new Date(), businessDate: this.today, user: { ...store.user, role }, shift, settings: {}, id: randomUUID };
  }

  async do(name, input, { store = this.owner, shift = this.shift } = {}) {
    return (await run(store, commands[name], input, this.ctx(store, shift))).result;
  }

  guest(rooms, nights, more = {}) {
    return { customer: { LastName: more.name ?? 'Sample', FirstName: 'Guest' }, rooms: rooms.map((room) => ({ room })), arrival: this.today, departure: plus(this.today, nights), adults: 1, checkInNow: true, source: 'WalkIn', ...more.input };
  }

  async booking(rooms, nights, more) {
    return (await this.do('book', this.guest(rooms, nights, more))).booking;
  }

  // What many do at once

  differs(scene, what, detail) {
    const known = this.findings.find((finding) => finding.scene === scene && finding.what === what);
    if (known) known.times += 1;
    else this.findings.push({ scene, what, detail, times: 1 });
  }

  same(scene, what, expected, found) {
    if (JSON.stringify(expected) !== JSON.stringify(found)) this.differs(scene, what, `expected ${JSON.stringify(expected)}, found ${JSON.stringify(found)}`);
  }

  /** One alone, to compare the times with. */
  async alone() {
    const at = Date.now();
    this.requests = 0;
    await this.do('book', this.guest([this.rooms[9]], 1, { input: { arrival: plus(this.today, 60), departure: plus(this.today, 61), checkInNow: false } }), { store: this.device() });
    this.reports.push({ scene: 'one booking with nobody else', count: 1, passed: 1, seconds: (Date.now() - at) / 1000, slowest: (Date.now() - at) / 1000, messages: {}, note: `${this.requests} requests` });
  }

  /** Everybody at once. Whoever is refused must get an answer in words, and never a server error. */
  async together(scene, count, act) {
    const started = Date.now();
    this.requests = 0;
    const answers = await Promise.all(Array.from({ length: count }, async (_, index) => {
      const at = Date.now();
      try {
        return { index, result: await act(index, this.device()), ms: Date.now() - at };
      } catch (error) {
        return { index, error, ms: Date.now() - at };
      }
    }));
    const refused = answers.filter((answer) => answer.error);
    const messages = {};
    for (const { error } of refused) {
      const kind = error instanceof CommandError ? 'command' : `server ${error.status ?? error.name}`;
      const text = `${kind}: ${error.message.replaceAll(this.mark, 'x').replace(/\d+(,\d+)*(\.\d+)?/g, '#').replace(/(# [A-Z][a-z]{2}( #)?(, )?)+/g, '(days)')}`;
      messages[text] = (messages[text] ?? 0) + 1;
      if (!(error instanceof CommandError) && !REFUSALS.has(error.status)) this.differs(scene, `an answer that is not a refusal: ${error.status ?? error.name}`, error.message);
      else if (TECHNICAL.test(error.message) || error.message.trim() === '') this.differs(scene, 'a message a clerk cannot act on', error.message);
    }
    const slowest = Math.max(...answers.map((answer) => answer.ms));
    this.reports.push({ scene, count, passed: count - refused.length, seconds: (Date.now() - started) / 1000, slowest: slowest / 1000, messages, note: `${Math.round(this.requests / count)} requests each` });
    return answers;
  }

  wins = (answers) => answers.filter((answer) => !answer.error);

  folio = async (booking) => {
    const [lines, payments, nights] = await Promise.all(['folioLine', 'payment', 'roomNight'].map((type) => this.owner.list(type, { where: { Booking: booking } })));
    return { lines, payments, nights };
  };

  async scenes(only, tell = () => {}) {
    const all = {
      alone: () => this.alone(),
      book: () => this.bookTheSameRooms(), pay: () => this.payOnce(), split: () => this.payInParts(), deposit: () => this.returnOnce(), refund: () => this.refundOnce(),
      leave: () => this.leaveOnce(), move: () => this.moveToOneRoom(), shift: () => this.oneDrawer(), charge: () => this.chargeWhileLeaving(),
      close: () => this.payWhileClosing(), pairs: () => this.pairs(), end: () => this.arriveOrCancel(), post: () => this.postOnce(), numbers: () => this.numbers(),
    };
    for (const [name, scene] of Object.entries(all)) {
      if (only && !only.includes(name)) continue;
      await scene();
      tell();
    }
  }

  async bookTheSameRooms() {
    const { rooms, pick, today, clerks } = this;
    const scene = 'book overlapping stays';
    const first = plus(today, 1);
    const ten = rooms.slice(0, 10);
    const wanted = Array.from({ length: clerks }, (_, i) => {
      const from = pick(0, 13);
      const start = pick(0, 9);
      return { name: `Rush-${this.mark}-${i}`, rooms: Array.from({ length: pick(1, 3) }, (_, n) => ten[(start + n) % 10]), arrival: plus(first, from), nights: pick(1, 5), deposit: pick(0, 1) === 1 ? pick(100, 999) : 0 };
    });
    const answers = await this.together(scene, clerks, (i, store) => {
      const { name, rooms: chosen, arrival, nights, deposit } = wanted[i];
      const input = { arrival, departure: plus(arrival, nights), checkInNow: false, source: 'Phone', deposit: deposit ? { method: this.ids.Cash, amount: deposit } : null };
      return this.do('book', this.guest(chosen, nights, { name, input }), { store });
    });
    const wins = this.wins(answers);
    if (wins.length === 0) return this.differs(scene, 'nobody could book', '');

    const held = (await Promise.all(ten.map((room) => this.owner.list('roomNight', { where: { Room: room }, state: 'Held' })))).flat();
    const places = held.map((night) => `${night.data.Room} ${night.data.Night}`);
    this.same(scene, 'a room-night with two holders', new Set(places).size, places.length);
    this.same(scene, 'nights held', sum(wins, ({ index }) => wanted[index].nights * wanted[index].rooms.length), held.length);
    for (const { index, result } of wins) {
      const { nights, rooms: chosen, deposit } = wanted[index];
      const folio = await this.folio(result.booking);
      this.same(scene, 'nights, charges, total and deposit of one booking', [nights * chosen.length, nights * chosen.length, nights * chosen.length * PRICE, deposit * 100],
        [folio.nights.length, folio.lines.length, sum(folio.lines, (line) => cents(line.data.LineTotal)), sum(folio.payments, (payment) => cents(payment.data.Amount))]);
      this.same(scene, 'each charge belongs to a night', folio.nights.map((night) => night.id).sort(), folio.lines.map((line) => line.data.RoomNight).sort());
    }
    // Nothing may be left of a refused one: the guest is made in the same batch
    const customers = (await this.owner.list('customer')).filter((customer) => customer.data.LastName.startsWith(`Rush-${this.mark}`));
    this.same(scene, 'guests of refused bookings were kept', wins.length, customers.length);
    const bookings = (await this.owner.list('booking')).filter((booking) => booking.data.GuestName?.includes(`Rush-${this.mark}`));
    this.same(scene, 'bookings kept', wins.length, bookings.length);
    const isFree = (want) => want.rooms.every((room) => Array.from({ length: want.nights }, (_, n) => `${room} ${plus(want.arrival, n)}`).every((place) => !places.includes(place)));
    const lost = answers.filter((answer) => answer.error && isFree(wanted[answer.index]));
    this.reports.at(-1).note += `; ${lost.length} of the refused stays were still free at the end`;
    for (const { index } of lost.slice(0, 1)) {
      const { name, rooms: chosen, arrival, nights } = wanted[index];
      await this.do('book', this.guest(chosen, nights, { name: `Again-${name}`, input: { arrival, departure: plus(arrival, nights), checkInNow: false, source: 'Phone' } })).catch((error) => this.differs(scene, 'a free room cannot be booked afterwards', error.message));
    }
  }

  async payOnce() {
    const scene = 'pay the same bill';
    const booking = await this.booking([this.rooms[10]], 2, { input: { departure: plus(this.today, 2) } });
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('takePayment', { booking, method: this.ids.Cash, amount: 2240 }, { store }));
    this.same(scene, 'payments that got through', 1, this.wins(answers).length);
    this.same(scene, 'balance and money received', [0, 2240], [(await bill(this.owner, { booking })).totals.balance, sum((await this.folio(booking)).payments, (payment) => payment.data.Amount)]);
    this.paid = booking;
  }

  async payInParts() {
    const scene = 'pay one bill in 100s';
    const booking = await this.booking([this.rooms[11]], 1);
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('takePayment', { booking, method: this.ids.Cash, amount: 100 }, { store }));
    const { payments } = await this.folio(booking);
    this.same(scene, 'payments kept', this.wins(answers).length, payments.length);
    this.same(scene, 'places in the bill', payments.map((_, i) => i + 1), payments.map((payment) => payment.data.Seq).sort((a, b) => a - b));
    if (payments.length > 11) this.differs(scene, 'paid more than is owed', payments.length);
  }

  async returnOnce() {
    const scene = 'return the same deposit';
    const booking = await this.booking([this.rooms[12]], 1, { input: { deposit: { method: this.ids.Cash, amount: 500 } } });
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('returnDeposit', { booking }, { store }));
    this.same(scene, 'returns that got through', 1, this.wins(answers).length);
    this.same(scene, 'deposit held', 0, (await bill(this.owner, { booking })).totals.depositHeld);
  }

  async refundOnce() {
    const scene = 'refund the same payment';
    const booking = await this.booking([this.rooms[13]], 1);
    const { payment } = await this.do('takePayment', { booking, method: this.ids.Cash, amount: 1120 });
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('refundPayment', { payment, reason: 'Paid twice', approvedBy: this.ids.Supervisor }, { store }));
    this.same(scene, 'refunds that got through', 1, this.wins(answers).length);
    this.same(scene, 'balance', 1120, (await bill(this.owner, { booking })).totals.balance);
  }

  async leaveOnce() {
    const scene = 'check out the same guest';
    const booking = await this.booking([this.rooms[14]], 3);
    await this.do('takePayment', { booking, method: this.ids.Cash, amount: 1120 });
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('checkOut', { booking }, { store }));
    this.same(scene, 'check-outs that got through', 1, this.wins(answers).length);
    const { nights, lines } = await this.folio(booking);
    this.same(scene, 'nights held and charges left', [1, 112000], [nights.filter((night) => night.state === 'Held').length, sum(lines.filter((line) => line.state === 'Posted'), (line) => cents(line.data.LineTotal))]);
    this.same(scene, 'times the room was sent to cleaning', 1, (await this.owner.list('roomState', { where: { Room: this.rooms[14] } })).length);
  }

  async moveToOneRoom() {
    const scene = 'move into the same room';
    const target = this.rooms[29];
    const guests = [];
    for (let i = 0; i < 9; i++) guests.push(await this.booking([this.rooms[20 + i]], 2));
    const answers = await this.together(scene, this.crowd, (i, store) => this.do('moveRoom', { booking: guests[i % 9], fromRoom: this.rooms[20 + (i % 9)], toRoom: target }, { store }));
    this.same(scene, 'moves that got through', 1, this.wins(answers).length);
    this.same(scene, 'nights held in the room', 2, (await this.owner.list('roomNight', { where: { Room: target }, state: 'Held' })).length);
    for (const booking of guests) {
      const { nights, lines } = await this.folio(booking);
      const posted = lines.filter((line) => line.state === 'Posted');
      this.same(scene, 'each guest has one room, with its charges', [2, 224000], [nights.filter((night) => night.state === 'Held').length, sum(posted, (line) => cents(line.data.LineTotal))]);
    }
  }

  async oneDrawer() {
    const scene = 'open a shift on the same drawer';
    const drawer = `Rush ${this.mark}`;
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('openShift', { drawer, openingCash: 500, cashier: this.ids['Front desk'] }, { store }));
    this.same(scene, 'shifts opened', [1, 1], [this.wins(answers).length, (await this.owner.list('shift', { where: { Drawer: drawer } })).length]);
  }

  /** A charge is saved while the guest is checked out. Whoever is first, nobody may leave with an open bill unnoticed. */
  async chargeWhileLeaving() {
    const scene = 'charge a guest who is being checked out';
    for (let round = 0; round < 10; round++) {
      const booking = await this.booking([this.rooms[30 + round]], 1);
      await this.do('takePayment', { booking, method: this.ids.Cash, amount: 1120 });
      const answers = await this.together(scene, 2, (i, store) => (i === 1 ? this.do('checkOut', { booking }, { store })
        : this.do('addCharge', { booking, kind: 'Other', description: 'Telephone', unitPrice: 100 }, { store })));
      const { totals } = await bill(this.owner, { booking });
      const { state } = await this.owner.get(booking);
      if (state === 'CheckedOut' && totals.balance !== 0) return this.differs(scene, 'a guest is checked out with an open bill that nobody approved', `round ${round + 1}, two clerks at once: balance ${totals.balance}, both got through: ${this.wins(answers).length === 2}`);
    }
  }

  /** The count of a shift must hold every payment that was saved in it. */
  async payWhileClosing() {
    const scene = 'take payments while the shift is being closed';
    for (let round = 0; round < 10; round++) {
      const { shift } = await this.do('openShift', { drawer: `Closing ${this.mark} ${round}`, openingCash: 0, cashier: this.ids['Front desk'] });
      const { booking } = await this.do('book', this.guest([this.rooms[0]], 1, { input: { arrival: plus(this.today, 30 + round), departure: plus(this.today, 31 + round), checkInNow: false } }));
      await this.together(scene, 2, (i, store) => (i === 1 ? this.do('closeShift', { shift, counted: { cash: 0 }, note: 'x' }, { store, shift })
        : this.do('takePayment', { booking, method: this.ids.Cash, amount: 100 }, { store, shift })));
      const [entry, report] = [await this.owner.get(shift), await shiftReport(this.owner, { shift })];
      if (entry.state !== 'Closed') continue;
      const paid = sum(await this.owner.list('payment', { where: { Shift: shift }, state: 'Posted' }), (payment) => payment.data.Amount);
      if (entry.data.ExpectedCash !== paid) return this.differs(scene, 'a payment is in a closed shift but not in its count', `round ${round + 1}, two clerks at once: the shift was closed with ${entry.data.ExpectedCash} expected, and holds ${paid} of payments; the shift report shows ${report.expected?.cash}`);
    }
  }

  /** Two people do two things that do not go together, each of them allowed alone. */
  async pairs() {
    const cash = this.ids.Cash;
    for (let round = 0; round < 5; round++) {
      const arrival = plus(this.today, 45 + round);
      const { booking } = await this.do('book', this.guest([this.rooms[1]], 1, { input: { arrival, departure: plus(arrival, 1), checkInNow: false } }));
      const { payment } = await this.do('takePayment', { booking, method: cash, amount: 1120 }, { store: this.device() });
      const scene = 'refund a payment and void it at once';
      await this.together(scene, 2, (i, store) => (i === 0 ? this.do('refundPayment', { payment, reason: 'Paid twice', approvedBy: this.ids.Supervisor }, { store })
        : this.do('voidPayment', { payment, reason: 'Wrong guest' }, { store: this.device(this.supervisor) })));
      const { totals } = await bill(this.owner, { booking });
      if (totals.balance > 1120) {
        this.differs(scene, 'money is given back that the bill no longer holds', `round ${round + 1}: the guest paid 1120 once and owes ${totals.balance} for a stay of 1120`);
        break;
      }
    }
    for (let round = 0; round < 5; round++) {
      const scene = 'make a stay longer while the guest is checked out';
      const room = this.rooms[2 + round];
      const { booking } = await this.do('book', this.guest([room], 1, { input: { arrival: this.today, departure: plus(this.today, 1) } }));
      await this.do('takePayment', { booking, method: cash, amount: 1120 });
      await this.together(scene, 2, (i, store) => (i === 0 ? this.do('extendStay', { booking, departure: plus(this.today, 2) }, { store }) : this.do('checkOut', { booking }, { store })));
      const { nights } = await this.folio(booking);
      const held = nights.filter((night) => night.state === 'Held').length;
      if ((await this.owner.get(booking)).state === 'CheckedOut' && held > 1) {
        this.differs(scene, 'a guest who left still holds a room', `round ${round + 1}: ${held} nights held, balance ${(await bill(this.owner, { booking })).totals.balance}`);
        break;
      }
    }
  }

  async arriveOrCancel() {
    const scene = 'check in, cancel and mark as a no show at once';
    const { booking } = await this.do('book', this.guest([this.rooms[19]], 2, { input: { arrival: plus(this.today, 0), checkInNow: false, source: 'Phone' } }));
    const acts = ['checkIn', 'cancelBooking', 'markNoShow'];
    const answers = await this.together(scene, this.crowd, (i, store) => this.do(acts[i % 3], { booking, reason: 'Rush' }, { store }));
    this.same(scene, 'only one got through', 1, this.wins(answers).length);
    const { state } = await this.owner.get(booking);
    const { nights, lines } = await this.folio(booking);
    const held = nights.filter((night) => night.state === 'Held').length;
    const owed = sum(lines.filter((line) => line.state === 'Posted'), (line) => cents(line.data.LineTotal));
    this.same(scene, `nights and charges when ${state}`, state === 'InHouse' ? [2, 224000] : [0, 0], [held, owed]);
  }

  async postOnce() {
    const scene = 'post the same day';
    if ((await this.owner.list('account', { limit: 1 })).length === 0) {
      const { ACCOUNTS } = await import('../web/parts/books/chart.mjs');
      await this.owner.batch(ACCOUNTS.map((data) => ({ op: 'create', contentType: 'account', id: randomUUID(), data: { ...data } })), { key: randomUUID() });
    }
    await this.together(scene, this.crowd, (_, store) => this.do('postDay', { date: this.today }, { store }));
    const again = await run(this.owner, commands.postDay, { date: this.today }, this.ctx(this.owner, this.shift));
    this.same(scene, 'posting once more', true, again.nothing === true);
  }

  /** Numbers run without a gap, whatever was refused in between. */
  async numbers() {
    const kept = {};
    for (const type of ['booking', 'payment', 'shift', 'journal']) {
      const numbers = (await this.owner.list(type)).map((entry) => Number(entry.data.Number.split('-').at(-1))).sort((a, b) => a - b);
      this.same('numbers', `${type} numbers without a gap or a double`, numbers.length, new Set(numbers).size === numbers.length ? numbers.at(-1) ?? 0 : -1);
      kept[type] = numbers.length;
    }
    console.log(`numbers looked at: ${JSON.stringify(kept)}`);
  }
}

async function main() {
  const { values } = parseArgs({ options: {
    url: { type: 'string' }, as: { type: 'string', default: 'clerk' }, seed: { type: 'string', default: '1' }, clerks: { type: 'string', default: '200' },
    crowd: { type: 'string', default: '50' }, only: { type: 'string' },
  } });
  if (!values.url) throw new Error('Say where the server is: --url http://127.0.0.1:5160');
  const rush = new Rush({ baseUrl: values.url, password: process.env.SUITE_PASSWORD, username: process.env.SUITE_USER, as: values.as, seed: Number(values.seed), clerks: Number(values.clerks), crowd: Number(values.crowd) });
  await rush.start();
  await rush.scenes(values.only?.split(','), () => {
    for (const { scene, count, passed, seconds, slowest, messages, note } of rush.reports.splice(0)) {
      console.log(`${scene}: ${passed} of ${count} got through in ${seconds.toFixed(1)} s, slowest answer ${slowest.toFixed(1)} s${note ? `; ${note}` : ''}`);
      for (const [text, times] of Object.entries(messages).sort(([, a], [, b]) => b - a)) console.log(`    ${String(times).padStart(4)} x ${text}`);
    }
  });
  for (const { scene, what, detail, times } of rush.findings) console.log(`DIFFERENCE (as ${values.as}, seed ${values.seed}, ${times} times) ${scene}: ${what}\n    ${detail}`);
  if (rush.findings.length === 0) console.log(`No difference found, working as ${values.as}.`);
  process.exitCode = rush.findings.length > 0 ? 1 : 0;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) await main();
