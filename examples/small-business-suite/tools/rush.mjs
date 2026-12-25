#!/usr/bin/env node
// Many clerks press Save at the same moment, against a real server that runs the hotel package. It looks for bugs: rooms sold
// twice, half-saved bookings, money counted twice, gaps in the numbers, and refusals that a clerk cannot act on.
//
//   node tools/build-package.mjs
//   (start a server with the settings in package/dist/self-transitions.example.txt)
//   SUITE_PASSWORD=... node tools/rush.mjs --url http://127.0.0.1:5160 [--as clerk|owner|admin] [--seed 1] [--clerks 200] [--crowd 50] [--desks 20]
//     [--only pay,refund]
//
// It makes its own rooms and bookings each time, so it can run again on the same server.

import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { loadavg } from 'node:os';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { ApiStore } from '../web/engine/api-store.mjs';
import { CommandError } from '../web/engine/errors.mjs';
import { run } from '../web/engine/run.mjs';
import { isUncertain } from '../web/shell/errors.mjs';
import * as commands from '../web/parts/hotel/commands.mjs';
import { ACCOUNTS, CODES } from '../web/parts/books/chart.mjs';
import { trialBalance } from '../web/parts/books/reports.mjs';
import { bill, guestLedger, shiftReport } from '../web/parts/hotel/reports.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { checkStock, valuation } from '../web/parts/inventory/reports.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { prepareServer } from './compare-with-server.mjs';

const packageDocument = JSON.parse(readFileSync(new URL('../package/dist/hotel.json', import.meta.url), 'utf8'));
const DAY = 86_400_000;
const dateOf = (time) => new Date(time + 8 * 3_600_000).toISOString().slice(0, 10);
const plus = (day, count) => dateOf(Date.parse(`${day}T00:00:00+08:00`) + count * DAY);
const cents = (amount) => Math.round(amount * 100);
const sum = (rows, amount) => rows.reduce((total, row) => total + amount(row), 0);
const PRICE = 112000;
// As many as may book in the same moment without one error. docs/known-limits.md says what was measured.
const DESKS = 20;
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
  longest = 0;

  constructor({ baseUrl, password, username = 'admin', as = 'clerk', seed = 1, clerks = 200, crowd = 50, desks = DESKS, roomCount = 40, sends = 1 }) {
    Object.assign(this, { roomCount, sends, baseUrl, password, username, as, clerks, crowd, desks, pick: chance(seed), today: dateOf(Date.now()), mark: randomUUID().slice(0, 6), ids: {} });
  }

  // Set-up

  async start() {
    const { baseUrl, password, username } = this;
    const { Owner, Supervisor, 'Front desk': desk } = await prepareServer({ baseUrl, packageDocument, roles: ['Owner', 'Supervisor', 'Front desk'], username, password });
    const admin = new ApiStore({ baseUrl, packageDocument });
    await admin.login(username, password);
    // A busy server is slow to answer, and that is no reason to stop
    const [owner, supervisor] = [this.device(Owner), this.device(Supervisor)];
    Object.assign(this, { owner, supervisor, crew: { owner, clerk: desk, admin }[this.as] });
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
    add('Front desk', 'staff', { Name: `Dan ${mark}`, Position: this.as === 'clerk' ? 'Front desk' : 'Owner', UserId: this.crew.user.id });
    if (this.as !== 'owner') add('Owner', 'staff', { Name: `Ona ${mark}`, Position: 'Owner', UserId: owner.user.id });
    add('type', 'roomType', { Name: `Standard ${mark}`, Use: 'Guest', Capacity: 2 });
    add('rate', 'roomRate', { RoomType: ids.type, Name: 'Normal', RoomOnly: PRICE / 100, WithBreakfast: PRICE / 100 + 200, DefaultFor: ids.type });
    this.rooms = Array.from({ length: this.roomCount }, (_, i) => {
      add(`room${i}`, 'room', { Code: `${mark}-${i + 1}`, RoomType: ids.type });
      return ids[`room${i}`];
    });
    for (let from = 0; from < steps.length; from += 100) await owner.batch(steps.slice(from, from + 100), { key: randomUUID() });
  }

  /** A second person of the front desk with a drawer of their own, because one person has one open shift. Made once: a server takes five new accounts an hour. */
  secondClerk() {
    this.second ??= (async () => {
      const { baseUrl, password, username, mark } = this;
      const { 'Front desk': store } = await prepareServer({ baseUrl, packageDocument, roles: ['Front desk'], username, password });
      const staff = randomUUID();
      await this.owner.batch([{ op: 'create', contentType: 'staff', id: staff, data: { Name: `Eva ${mark}`, Position: 'Front desk', UserId: store.user.id } }], { key: randomUUID() });
      return { store, staff };
    })();
    return this.second;
  }

  /** Each clerk works on a device of their own: another store object on the same sign-in. `asInTheSuite` stops waiting as early as the suite does. */
  device(store = this.crew, { asInTheSuite = false } = {}) {
    // With more than one send, what met a server that is too busy goes out again under the same key, as the queue of the suite does
    const counting = async (...args) => {
      for (let left = this.sends; ; left--) {
        this.requests += 1;
        const began = Date.now();
        const response = await fetch(...args).finally(() => { this.longest = Math.max(this.longest, Date.now() - began); });
        const isBusy = response.status >= 500 || (response.status === 409 && (await response.clone().text()).includes('still in progress'));
        if (!isBusy || left <= 1) return response;
        await new Promise((resolve) => setTimeout(resolve, 1000));
        this.resent = (this.resent ?? 0) + 1;
      }
    };
    const own = new ApiStore({ baseUrl: this.baseUrl, packageDocument, fetch: counting, ...(!asInTheSuite && { timeoutMs: 120_000 }) });
    own.resume(store.session);
    // What was on its way when an error came, so that it can be sent again exactly as it was
    const { send } = own;
    own.send = async (body, key) => {
      own.unanswered = { body, key };
      const answer = await send.call(own, body, key).catch((error) => {
        if (!isUncertain(error)) own.unanswered = null;
        throw error;
      });
      own.unanswered = null;
      return answer;
    };
    return own;
  }

  ctx(store, shift) {
    const role = store.user.roles[0];
    return { now: new Date(), businessDate: this.today, user: { ...store.user, role }, shift, settings: {}, id: randomUUID };
  }

  /** The supervisor types a password at the clerk's desk: the approval goes out with a sign-in of their own. */
  command(name, input) {
    return withApproval(commands[name], input.approvedBy ? this.device(this.supervisor) : null);
  }

  async do(name, input, { store = this.owner, shift = this.shift } = {}) {
    return (await run(store, this.command(name, input), input, this.ctx(store, shift))).result;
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
    await this.do('book', this.guest([this.rooms[16]], 1, { input: { arrival: plus(this.today, 60), departure: plus(this.today, 61), checkInNow: false } }), { store: this.device() });
    this.reports.push({ load: loadavg()[0], scene: 'one booking with nobody else', count: 1, passed: 1, seconds: (Date.now() - at) / 1000, slowest: (Date.now() - at) / 1000, messages: {}, note: `${this.requests} requests` });
  }

  /** Everybody at once. Whoever is refused must get an answer in words, and never a server error, unless `mayFail` says that there are more than the server takes. */
  async together(scene, count, act, { mayFail = false, asInTheSuite = () => false } = {}) {
    const started = Date.now();
    this.requests = 0;
    this.longest = 0;
    const answers = await Promise.all(Array.from({ length: count }, async (_, index) => {
      const [at, store] = [Date.now(), this.device(undefined, { asInTheSuite: asInTheSuite(index) })];
      try {
        return { index, store, result: await act(index, store), ms: Date.now() - at };
      } catch (error) {
        return { index, store, error, ms: Date.now() - at };
      }
    }));
    const refused = answers.filter((answer) => answer.error);
    const messages = {};
    for (const { error } of refused) {
      const kind = error instanceof CommandError ? 'command' : `server ${error.status ?? error.name}`;
      const text = `${kind}: ${error.message.replaceAll(this.mark, 'x').replace(/\d+(,\d+)*(\.\d+)?/g, '#').replace(/(# [A-Z][a-z]{2}( #)?(, )?)+/g, '(days)')}`;
      messages[text] = (messages[text] ?? 0) + 1;
      if (mayFail && isUncertain(error)) continue;
      if (!(error instanceof CommandError) && !REFUSALS.has(error.status)) this.differs(scene, `an answer that is not a refusal: ${error.status ?? error.name}`, error.message);
      else if (TECHNICAL.test(error.message) || error.message.trim() === '') this.differs(scene, 'a message a clerk cannot act on', error.message);
    }
    const slowest = Math.max(...answers.map((answer) => answer.ms));
    this.reports.push({ load: loadavg()[0], scene, count, passed: count - refused.length, seconds: (Date.now() - started) / 1000, slowest: slowest / 1000, messages, note: `${Math.round(this.requests / count)} requests each, the longest ${(this.longest / 1000).toFixed(1)} s` });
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
      desks: () => this.bookAtTheDesks(), book: () => this.bookInACrowd(), pay: () => this.payOnce(), split: () => this.payInParts(), deposit: () => this.returnOnce(), refund: () => this.refundOnce(),
      leave: () => this.leaveOnce(), move: () => this.moveToOneRoom(), shift: () => this.oneDrawer(), charge: () => this.chargeWhileLeaving(),
      close: () => this.payWhileClosing(), pairs: () => this.pairs(), end: () => this.arriveOrCancel(), sell: () => this.sellTheSameStock(), post: () => this.postOnce(), ledgers: () => this.ledgers(), numbers: () => this.numbers(),
    };
    for (const [name, scene] of Object.entries(all)) {
      if (only && !only.includes(name)) continue;
      await scene();
      tell();
    }
  }

  /** As many as a small business has, three times over. Not one of them may see an error. */
  async bookAtTheDesks() {
    for (let round = 0; round < 3; round++) await this.bookTheSameRooms(`book overlapping stays, ${this.desks} at once`, this.desks, { from: 100 + 20 * round });
  }

  /**
   * More than the server takes. An error is only counted, but when the server says so it must be true that nothing was saved, and the second press must
   * work. When a device stops waiting nobody can say whether it was saved, and then the second press must find it. Every other device waits longer than
   * the suite does, or hardly any of them would hear the server's own error.
   */
  bookInACrowd() {
    return this.bookTheSameRooms(`book overlapping stays, ${this.clerks} at once`, this.clerks, { from: 1, mayFail: true });
  }

  /** `from` says how many days from today the stays begin, so that each crowd has nights of its own. */
  async bookTheSameRooms(scene, count, { from, mayFail = false }) {
    const { rooms, pick, today } = this;
    const mark = `Rush-${this.mark}-${from}-`;
    const first = plus(today, from);
    const ten = rooms.slice(0, 10);
    const wanted = Array.from({ length: count }, (_, i) => {
      const [after, start] = [pick(0, 13), pick(0, 9)];
      const [chosen, nights] = [Array.from({ length: pick(1, 3) }, (_, n) => ten[(start + n) % 10]), pick(1, 5)];
      return { name: `${mark}${i}-`, rooms: chosen, arrival: plus(first, after), nights, deposit: pick(0, 1) === 1 ? pick(100, 999) : 0 };
    });
    const book = (i, store) => {
      const { name, rooms: chosen, arrival, nights, deposit } = wanted[i];
      const input = { arrival, departure: plus(arrival, nights), checkInNow: false, source: 'Phone', deposit: deposit ? { method: this.ids.Cash, amount: deposit } : null };
      return this.do('book', this.guest(chosen, nights, { name, input }), { store });
    };
    const kept = async () => (await this.owner.list('booking')).filter((booking) => booking.data.GuestName?.includes(mark));
    const answers = await this.together(scene, count, book, { mayFail, asInTheSuite: (i) => !mayFail || i % 2 === 0 });
    const report = this.reports.at(-1);
    const wins = this.wins(answers).map(({ index, result }) => ({ index, booking: result.booking }));
    if (wins.length === 0) return this.differs(scene, 'nobody could book', '');
    const failed = answers.filter(({ error }) => error && isUncertain(error));
    if (failed.length > 0) wins.push(...await this.pressAgain(scene, failed, { book, report, isKept: (rows, i) => rows.some((row) => row.data.GuestName.includes(wanted[i].name)), kept }));

    const last = plus(first, 20);
    const held = (await Promise.all(ten.map((room) => this.owner.list('roomNight', { where: { Room: room }, state: 'Held' })))).flat().filter(({ data }) => data.Night >= first && data.Night < last);
    const places = held.map((night) => `${night.data.Room} ${night.data.Night}`);
    this.same(scene, 'a room-night with two holders', new Set(places).size, places.length);
    this.same(scene, 'nights held', sum(wins, ({ index }) => wanted[index].nights * wanted[index].rooms.length), held.length);
    for (const { index, booking } of wins) {
      const { nights, rooms: chosen, deposit } = wanted[index];
      const folio = await this.folio(booking);
      this.same(scene, 'nights, charges, total and deposit of one booking', [nights * chosen.length, nights * chosen.length, nights * chosen.length * PRICE, deposit * 100],
        [folio.nights.length, folio.lines.length, sum(folio.lines, (line) => cents(line.data.LineTotal)), sum(folio.payments, (payment) => cents(payment.data.Amount))]);
      this.same(scene, 'each charge belongs to a night', folio.nights.map((night) => night.id).sort(), folio.lines.map((line) => line.data.RoomNight).sort());
    }
    // Nothing may be left of a refused one: the guest is made in the same batch
    const customers = (await this.owner.list('customer')).filter((customer) => customer.data.LastName.startsWith(mark));
    this.same(scene, 'guests of refused bookings were kept', wins.length, customers.length);
    this.same(scene, 'bookings kept', wins.map(({ booking }) => booking).sort(), (await kept()).map(({ id }) => id).sort());
    const isFree = (want) => want.rooms.every((room) => Array.from({ length: want.nights }, (_, n) => `${room} ${plus(want.arrival, n)}`).every((place) => !places.includes(place)));
    const lost = wanted.filter((want, i) => !wins.some(({ index }) => index === i) && isFree(want));
    report.note += `; ${lost.length} of the refused stays were still free at the end`;
    for (const { name, rooms: chosen, arrival, nights } of lost.slice(0, 1)) {
      await this.do('book', this.guest(chosen, nights, { name: `Again-${name}`, input: { arrival, departure: plus(arrival, nights), checkInNow: false, source: 'Phone' } })).catch((error) => this.differs(scene, 'a free room cannot be booked afterwards', error.message));
    }
  }

  /**
   * After the crowd everybody who saw an error presses again, once. What had been sent goes out exactly as it was, under the same key, and the server
   * says whether it knew it already. What the server refuses now is entered anew, because others took the next number or the room since. Gives back the
   * bookings that were made this way.
   */
  async pressAgain(scene, failed, { book, report, isKept, kept }) {
    const before = await kept();
    const made = [];
    const counts = { sent: 0, unsent: 0, silent: 0, found: 0, refused: 0 };
    for (const { index, store, error: { status } } of failed) {
      const { unanswered } = store;
      counts[unanswered ? 'sent' : 'unsent'] += 1;
      if (status === 0) counts.silent += 1;
      const wasThere = isKept(before, index);
      try {
        const [booking, replayed] = unanswered ? await this.sendAgain(scene, store, unanswered) : [];
        if (wasThere || replayed) counts.found += 1;
        if (status !== 0 && (wasThere || replayed)) this.differs(scene, 'it was saved although the server answered with an error', `clerk ${index}, answered ${status}`);
        if (wasThere && !replayed) this.differs(scene, 'the second press does not find what was saved', `clerk ${index}`);
        made.push({ index, booking: booking ?? (await book(index, store)).booking });
      } catch (error) {
        counts.refused += 1;
        if (!(error instanceof CommandError)) this.differs(scene, 'the second press does not work', `${error.status ?? error.name}: ${error.message}`);
      }
    }
    report.after = `errors shown: ${failed.length}, ${counts.sent} while saving and ${counts.unsent} before anything was sent, ${counts.silent} of them because the device stopped waiting; saved all the same: ${counts.found}; second press: ${made.length} booked, ${counts.refused} refused`;
    return made;
  }

  /** [booking, whether the server knew it already], or nothing when it is refused as it was and has to be entered anew. */
  async sendAgain(scene, store, { body, key }) {
    let answer;
    // The server may still be at it when a device has stopped waiting. The suite asks again by itself then.
    for (let left = 60; !answer; left--) {
      try {
        answer = await store.send(body, key);
      } catch (error) {
        if (error.status !== 409 || !/still in progress/.test(error.message) || left === 0) {
          if (!REFUSALS.has(error.status) || /Idempotency-Key/.test(error.message)) throw error;
          return [];
        }
        await new Promise((resolve) => { setTimeout(resolve, 1000); });
      }
    }
    const once = await store.send(body, key);
    this.same(scene, 'the third press of the same is answered as known', true, once.replayed === true);
    return [JSON.parse(body).steps.find((step) => step.contentType === 'booking').id, answer.replayed === true];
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
    const answers = await this.together(scene, this.crowd, (_, store) => this.do('returnDeposit', { booking, reason: 'Not needed', approvedBy: this.ids.Supervisor }, { store }));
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
    const one = await this.secondClerk();
    const answers = await this.together(scene, this.crowd, () => this.do('openShift', { drawer, openingCash: 500, cashier: one.staff }, { store: this.device(one.store) }));
    this.same(scene, 'shifts opened', [1, 1], [this.wins(answers).length, (await this.owner.list('shift', { where: { Drawer: drawer } })).length]);
    for (const { result: { shift } } of this.wins(answers)) await this.do('closeShift', { shift, counted: { cash: 500 } }, { store: this.device(one.store), shift });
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
    const one = await this.secondClerk();
    for (let round = 0; round < 10; round++) {
      const { shift } = await this.do('openShift', { drawer: `Closing ${this.mark} ${round}`, openingCash: 0, cashier: one.staff }, { store: this.device(one.store) });
      const { booking } = await this.do('book', this.guest([this.rooms[0]], 1, { input: { arrival: plus(this.today, 30 + round), departure: plus(this.today, 31 + round), checkInNow: false } }));
      await this.together(scene, 2, (i) => (i === 1 ? this.do('closeShift', { shift, counted: { cash: 0 }, note: 'x' }, { store: this.device(one.store), shift })
        : this.do('takePayment', { booking, method: this.ids.Cash, amount: 100 }, { store: this.device(one.store), shift })));
      const [entry, report] = [await this.owner.get(shift), await shiftReport(this.owner, { shift })];
      if (entry.state !== 'Closed') {
        await this.do('closeShift', { shift, counted: { cash: 0 }, note: 'x' }, { store: this.device(one.store), shift });
        continue;
      }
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
    await this.accounts();
    // The front desk does not post days.
    const poster = this.as === 'clerk' ? this.supervisor : this.crew;
    await this.together(scene, this.crowd, () => this.do('postDay', { date: this.today }, { store: this.device(poster) }));
    const again = await run(this.owner, commands.postDay, { date: this.today }, this.ctx(this.owner, this.shift));
    this.same(scene, 'posting once more', true, again.nothing === true);
  }

  async accounts() {
    if ((await this.owner.list('account', { limit: 1 })).length > 0) return;
    await this.owner.batch(ACCOUNTS.map((data) => ({ op: 'create', contentType: 'account', id: randomUUID(), data: { ...data } })), { key: randomUUID() });
  }

  /** 30 pieces are there and everybody sells one: 30 sales are kept, or the shop has sold what it does not have. */
  async sellTheSameStock() {
    const scene = 'sell the same stock';
    const pieces = 30;
    const settings = await this.owner.list('stockSetting');
    const places = await this.owner.list('location');
    const place = places[0]?.id ?? randomUUID();
    const steps = places.length > 0 ? [] : [{ op: 'create', contentType: 'location', id: place, data: { Name: 'Store', Kind: 'Store' } }];
    if (settings.length === 0) steps.push({ op: 'create', contentType: 'stockSetting', id: randomUUID(), data: { BelowZero: 'Refuse', Location: place } });
    if (steps.length > 0) await this.owner.batch(steps, { key: randomUUID() });
    const { id: item } = (await run(this.owner, stock.addItem, { code: `RUSH-${this.mark}`, name: 'Bottled water', unit: 'piece', price: 25, cost: 7.33, opening: { qty: pieces } }, this.ctx(this.owner, this.shift))).result;
    const answers = await this.together(scene, this.crowd, async (_, store) => (await run(store, till.sell, { lines: [{ item, qty: 1 }], payments: [{ method: this.ids.Cash }] }, this.ctx(store, this.shift))).result);
    const sold = this.wins(answers).length;
    const [lines, levels] = [await this.owner.list('saleLine', { where: { Item: item } }), await this.owner.list('stockLevel', { where: { Item: item } })];
    if (sold > pieces || sold === 0) this.differs(scene, 'sales that got through', `${sold} of ${pieces} pieces`);
    this.same(scene, 'sales kept and pieces left', [sold, pieces - sold], [lines.length, levels[0].data.Balance]);
  }

  /** After the rush every day is posted, and the books are compared with sums over the entries themselves. */
  async ledgers() {
    const scene = 'the books after the rush';
    const { owner, today } = this;
    await this.accounts();
    const all = {};
    for (const type of ['booking', 'folioLine', 'payment', 'stockMove', 'sale']) all[type] = await owner.list(type);
    const days = [...new Set(Object.values(all).flat().map((entry) => entry.data.BusinessDate).filter((day) => day && day <= today))].sort();
    for (const date of days) for (const post of [commands.postDay, till.postDay, stock.postDay]) await run(owner, post, { date }, this.ctx(owner, this.shift));

    const books = await trialBalance(owner, { to: today });
    const balanceOf = (code) => cents(books.rows.filter((row) => row.code === code).reduce((total, row) => total + row.debit - row.credit, 0));
    this.same(scene, 'the trial balance is equal and whole', [true, false], [books.balanced && books.totals.debits > 0, Boolean(books.capped)]);
    const uneven = (await owner.list('journal')).filter(({ data }) => sum(data.Lines, (line) => cents(line.Debit ?? 0)) !== sum(data.Lines, (line) => cents(line.Credit ?? 0)));
    this.same(scene, 'journals whose sides differ', 0, uneven.length);

    const posted = (type) => all[type].filter((entry) => entry.state === 'Posted').map((entry) => entry.data);
    const by = (rows) => Map.groupBy(rows, (row) => row.Booking);
    const [charges, payments] = [by(posted('folioLine')), by(posted('payment'))];
    const signed = ({ Kind, Amount }) => ({ Payment: 1, DepositUse: 1, Refund: -1 }[Kind] ?? 0) * cents(Amount);
    const inHand = ({ Kind, Amount }) => ({ Deposit: 1, DepositReturn: -1, DepositUse: -1 }[Kind] ?? 0) * cents(Amount);
    let [owed, held] = [0, 0];
    for (const { id } of all.booking) {
      const [lines, money] = [charges.get(id) ?? [], payments.get(id) ?? []];
      const charged = sum(lines, (line) => cents(line.LineTotal));
      const { totals } = await bill(owner, { booking: id });
      this.same(scene, 'a bill is its payments and what is owed', [charged - sum(money, signed), sum(money, inHand)], [cents(totals.balance), cents(totals.depositHeld)]);
      owed += sum(lines.filter((line) => line.BusinessDate <= today), (line) => cents(line.LineTotal)) - sum(money, signed);
      held += sum(money, inHand);
    }
    const report = await guestLedger(owner, { date: today }, this.ctx(owner, this.shift));
    this.same(scene, 'owed by guests: entries, report and account', [owed, owed], [cents(report.totals.balance), balanceOf(CODES.guestLedger)]);
    this.same(scene, 'deposits held: entries, report and account', [held, held], [cents(report.totals.depositHeld), -balanceOf(CODES.depositsHeld)]);

    const [value, check] = [await valuation(owner), await checkStock(owner)];
    this.same(scene, 'the stock value is its account', cents(value.total), balanceOf(CODES.inventory));
    this.same(scene, 'stock levels that are not the sum of their moves', 0, check.rows.length);
    console.log(`the books: ${days.length} days posted, ${all.booking.length} bills, debits ${books.totals.debits} and credits ${books.totals.credits}, owed ${owed / 100}, deposits ${held / 100}, stock ${value.total} in ${check.movements} moves`);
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
    crowd: { type: 'string', default: '50' }, desks: { type: 'string', default: String(DESKS) }, only: { type: 'string' },
  } });
  if (!values.url) throw new Error('Say where the server is: --url http://127.0.0.1:5160');
  const rush = new Rush({ baseUrl: values.url, password: process.env.SUITE_PASSWORD, username: process.env.SUITE_USER, as: values.as, seed: Number(values.seed), clerks: Number(values.clerks), crowd: Number(values.crowd), desks: Number(values.desks) });
  await rush.start();
  await rush.scenes(values.only?.split(','), () => {
    for (const { scene, count, passed, seconds, slowest, messages, note, after, load } of rush.reports.splice(0)) {
      console.log(`${scene}: ${passed} of ${count} got through in ${seconds.toFixed(1)} s, slowest answer ${slowest.toFixed(1)} s, load ${load.toFixed(0)}${note ? `; ${note}` : ''}`);
      for (const [text, times] of Object.entries(messages).sort(([, a], [, b]) => b - a)) console.log(`    ${String(times).padStart(4)} x ${text}`);
      if (after) console.log(`    ${after}`);
    }
  });
  for (const { scene, what, detail, times } of rush.findings) console.log(`DIFFERENCE (as ${values.as}, seed ${values.seed}, ${times} times) ${scene}: ${what}\n    ${detail}`);
  if (rush.findings.length === 0) console.log(`No difference found, working as ${values.as}.`);
  process.exitCode = rush.findings.length > 0 ? 1 : 0;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) await main();
