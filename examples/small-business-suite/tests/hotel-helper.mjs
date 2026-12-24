// What the hotel tests share: a small hotel with round prices, a clock that is set by hand, and short ways to run commands.
import assert from 'node:assert/strict';
import { fileURLToPath } from 'node:url';
import { buildPackages, readParts } from '../tools/build-package.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { CommandError } from '../web/engine/errors.mjs';
import { run } from '../web/engine/run.mjs';
import { ACCOUNTS } from '../web/parts/books/chart.mjs';
import * as commands from '../web/parts/hotel/commands.mjs';
import { activityLog, bill, guestLedger, shiftReport } from '../web/parts/hotel/reports.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { addDays } from '../web/shell/dates.mjs';

const { files } = buildPackages(readParts(fileURLToPath(new URL('../package/parts', import.meta.url))));
export const packageDocument = JSON.parse(files['hotel.json']);
export const selfTransitions = JSON.parse(files['self-transitions.json']);

export const DAY = '2026-03-02';
export const day = (n) => addDays(DAY, n);

const ID = {
  owner: '10000000-0000-4000-8000-000000000001', supervisor: '10000000-0000-4000-8000-000000000002', desk: '10000000-0000-4000-8000-000000000003',
};
export const OWNER = { id: ID.owner, name: 'Ona Reyes', role: 'Owner', roles: ['Owner'] };
export const SUPERVISOR = { id: ID.supervisor, name: 'Sol Cruz', role: 'Supervisor', roles: ['Supervisor'] };
export const CLERK = { id: ID.desk, name: 'Dan Lim', role: 'Front desk', roles: ['Front desk'] };

export class Hotel {
  static async open({ tax = {}, shift = true } = {}) {
    const hotel = new Hotel();
    hotel.store = new LocalStore(packageDocument, { user: OWNER, selfTransitions, timeZone: 'Asia/Manila', clock: () => hotel.ctx.now });
    hotel.ctx = { now: null, businessDate: null, user: OWNER, shift: null, settings: {}, id: () => crypto.randomUUID() };
    hotel.at(0);
    await hotel.setUp(tax);
    if (shift) await hotel.openShift();
    return hotel;
  }

  async setUp(tax) {
    this.ids = {};
    const steps = [];
    const add = (name, contentType, data) => {
      this.ids[name] = crypto.randomUUID();
      steps.push({ op: 'create', contentType, id: this.ids[name], data });
    };
    add('tax', 'taxSetting', { EffectiveFrom: '2024-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare', ...tax });
    for (const user of [OWNER, SUPERVISOR, CLERK]) add(user.role, 'staff', { Name: user.name, Position: user.role, UserId: user.id });
    for (const kind of ['Cash', 'Card', 'Cheque', 'EWallet', 'BankTransfer', 'OnCredit', 'FromDeposit']) add(kind, 'payMethod', { Name: kind, Kind: kind });
    add('standard', 'roomType', { Name: 'Standard', Use: 'Guest', Capacity: 2 });
    add('deluxe', 'roomType', { Name: 'Deluxe', Use: 'Guest', Capacity: 3 });
    add('hall', 'roomType', { Name: 'Hall', Use: 'Function' });
    for (const [code, type] of [['101', 'standard'], ['102', 'standard'], ['201', 'deluxe'], ['HALL', 'hall']]) add(code, 'room', { Code: code, RoomType: this.ids[type] });
    add('rate', 'roomRate', { RoomType: this.ids.standard, Name: 'Normal', RoomOnly: 1120, WithBreakfast: 1344, ExtraBed: 350, ExtraBreakfast: 180, DefaultFor: this.ids.standard });
    add('lowRate', 'roomRate', { RoomType: this.ids.standard, Name: 'Low season', RoomOnly: 1008, WithBreakfast: 1200, ExtraBed: 300 });
    add('deluxeRate', 'roomRate', { RoomType: this.ids.deluxe, Name: 'Normal', RoomOnly: 2240, DefaultFor: this.ids.deluxe });
    add('hallRate', 'roomRate', { RoomType: this.ids.hall, Name: 'Normal', RoomOnly: 5600, DefaultFor: this.ids.hall });
    add('towel', 'item', { Code: 'TOWEL', Name: 'Extra towel', Kind: 'Service', Unit: 'piece', Price: 75, DiscountEligible: false });
    for (const account of ACCOUNTS) steps.push({ op: 'create', contentType: 'account', id: crypto.randomUUID(), data: { ...account } });
    await this.store.batch(steps, { key: crypto.randomUUID() });
  }

  /** Sets the business day and the clock. The clock may run into the next morning while the shift stays open. */
  at(n, time = '10:00', clockDay = n) {
    this.ctx.businessDate = day(n);
    this.ctx.now = new Date(`${day(clockDay)}T${time}:00+08:00`);
    return this;
  }

  as(user) {
    this.store.user = user;
    this.ctx.user = user;
    return this;
  }

  async do(name, input = {}) {
    return (await run(this.store, withApproval(commands[name], { give: (given) => this.approve(given) }), input, this.ctx)).result;
  }

  /** Sends approvals under the sign-in of the person they name, as the approval dialog does. */
  async approve(steps) {
    const { UserId } = (await this.store.get(steps[0].data.ApprovedBy)).data;
    const before = this.store.user;
    this.store.user = [OWNER, SUPERVISOR, CLERK].find((user) => user.id === UserId);
    try { await this.store.batch(steps, { key: crypto.randomUUID() }); } finally { this.store.user = before; }
  }

  /** The clerk at a drawer of their own, because money goes into nobody else's. */
  async clerkAtWork() {
    await this.as(CLERK).openShift(1000, 'Second desk');
    return this;
  }

  async openShift(openingCash = 1000, drawer = 'Front') {
    this.ctx.shift = (await this.do('openShift', { drawer, openingCash })).shift;
    return this.ctx.shift;
  }

  async closeShift(cash, note) {
    const result = await this.do('closeShift', { shift: this.ctx.shift, counted: { cash }, note });
    this.ctx.shift = null;
    return result;
  }

  /** Closes the shift with its expected cash and starts the shift of another day. */
  async nextDay(n) {
    const { expected } = await shiftReport(this.store, { shift: this.ctx.shift });
    await this.closeShift(expected.cash);
    this.at(n);
    await this.openShift();
  }

  async book({ rooms = ['101'], from = 0, nights = 1, people = 1, ...more } = {}) {
    const { booking } = await this.do('book', {
      customer: { LastName: 'Sample', FirstName: 'Guest' }, rooms: rooms.map((r) => (typeof r === 'string' ? { room: this.ids[r] } : { ...r, room: this.ids[r.room] })),
      arrival: day(from), departure: day(from + nights), adults: people, checkInNow: from === 0, source: 'WalkIn', ...more,
    });
    return booking;
  }

  pay(booking, amount, more = {}) {
    return this.do('takePayment', { booking, method: this.ids.Cash, amount, ...more });
  }

  /** The newest note in the activity log, as { action, subject, detail, approvedBy, name }. */
  async lastNote() {
    const { rows } = await activityLog(this.store, { from: day(0), to: day(40) });
    return rows[0] ?? null;
  }

  bill(booking) {
    return bill(this.store, { booking });
  }

  async totals(booking) {
    return (await this.bill(booking)).totals;
  }

  /** The guest ledger as the journals have it, up to a day. */
  async inBooks(account, date) {
    const journals = await this.store.list('journal');
    const lines = journals.filter((j) => j.data.BusinessDate <= date).flatMap((j) => j.data.Lines).filter((l) => l.Account === account);
    return Math.round(lines.reduce((sum, l) => sum + l.Debit * 100 - l.Credit * 100, 0)) / 100;
  }

  ledger(date) {
    return guestLedger(this.store, { date });
  }
}

export const senior = (people = 1, entitled = 1, more = {}) => ({ kind: 'Senior', people, entitled, ids: Array.from({ length: entitled }, (_, i) => `OSCA-${i + 1}`), names: ['Ana Sample'], ...more });

/** A mistake the clerk can put right, told in words. */
export const refused = (promise, message) => assert.rejects(promise, (error) => {
  assert.ok(error instanceof CommandError, `${error.name}: ${error.message}`);
  assert.match(error.message, message);
  return true;
});
