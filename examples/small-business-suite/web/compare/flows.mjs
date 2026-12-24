// The same as hotel.mjs for whole pieces of work: each case is done with the suite's own commands in a small hotel made for it.
import { dec } from '../engine/decimal.mjs';
import { LocalStore } from '../engine/local-store.mjs';
import { run } from '../engine/run.mjs';
import { packageDocument, selfTransitions } from '../package/suite.mjs';
import { ACCOUNTS } from '../parts/books/chart.mjs';
import * as commands from '../parts/hotel/commands.mjs';
import { bill, dayReport, roomRevenue, shiftReport } from '../parts/hotel/reports.mjs';
import * as earlier from './earlier.mjs';

const USER = { id: '20000000-0000-4000-8000-000000000001', name: 'Sample clerk', role: 'Owner', roles: ['Owner'] };
const ROOMS = [['101', 1000], ['102', 1120], ['103', 1120], ['104', 1500]];
const SENIOR = { kind: 'Senior', people: 1, entitled: 1, ids: ['sample'], names: ['Sample'] };

class Desk {
  static async open({ day = '2026-03-05', openingCash = 0 } = {}) {
    const desk = new Desk();
    desk.ctx = { user: USER, shift: null, settings: {}, id: () => crypto.randomUUID() };
    desk.clock(day);
    desk.store = new LocalStore(packageDocument, { user: USER, selfTransitions, timeZone: 'Asia/Manila', clock: () => desk.ctx.now });
    await desk.setUp();
    desk.ctx.shift = (await desk.do('openShift', { drawer: 'Front desk', openingCash })).shift;
    return desk;
  }

  /** The clock can be past midnight while the business day is still the one before. */
  clock(day, time = '10:00', businessDate = day) {
    Object.assign(this.ctx, { businessDate, now: new Date(`${day}T${time}:00+08:00`) });
  }

  async setUp() {
    this.ids = {};
    const steps = [];
    const add = (name, contentType, data) => {
      this.ids[name] = crypto.randomUUID();
      steps.push({ op: 'create', contentType, id: this.ids[name], data });
    };
    add('tax', 'taxSetting', { EffectiveFrom: '2024-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' });
    add('clerk', 'staff', { Name: USER.name, Position: 'Owner', UserId: USER.id });
    for (const kind of ['Cash', 'Cheque', 'FromDeposit']) add(kind, 'payMethod', { Name: kind, Kind: kind });
    for (const [code, price] of ROOMS) {
      add(`type${code}`, 'roomType', { Name: `Type ${code}`, Use: 'Guest', Capacity: 2 });
      add(code, 'room', { Code: code, RoomType: this.ids[`type${code}`] });
      add(`rate${code}`, 'roomRate', { RoomType: this.ids[`type${code}`], Name: 'Normal', RoomOnly: price, DefaultFor: this.ids[`type${code}`] });
    }
    for (const account of ACCOUNTS) add(`account${account.Code}`, 'account', { ...account });
    await this.store.batch(steps, { key: crypto.randomUUID() });
  }

  /** The owner is signed in, so what needs an approval gets it from the owner, by the same helper as on the screens. */
  async do(name, input) {
    return (await run(this.store, commands[name], input, this.ctx)).result;
  }

  async book(room, arrival, departure, more = {}) {
    return (await this.do('book', { customer: { LastName: 'Sample' }, rooms: [{ room: this.ids[room] }], arrival, departure, adults: 1, ...more })).booking;
  }

  pay(booking, amount, more = {}) {
    return this.do('takePayment', { booking, method: 'Cash', amount, ...more });
  }

  charge(booking, description, unitPrice) {
    return this.do('addCharge', { booking, kind: 'Other', description, unitPrice });
  }

  day(date) {
    return dayReport(this.store, { date });
  }
}

const refusedByCommand = (error) => {
  if (error.name !== 'CommandError') throw error;
};

const FLOWS = [
  {
    id: 'deposit-returned-twice', given: 'Deposit 1,000.00, of which 600.00 was used. Return deposit is pressed twice: money given back',
    reason: 'What was already given back counts, so a deposit can be returned only once.',
    before: () => earlier.depositReturned({ taken: 1000, used: 600, timesPressed: 2 }),
    async now() {
      const desk = await Desk.open();
      const booking = await desk.book('101', '2026-03-05', '2026-03-06', { deposit: { method: 'Cash', amount: 1000 } });
      await desk.do('useDeposit', { booking, amount: 600 });
      await desk.do('returnDeposit', { booking });
      await desk.do('returnDeposit', { booking }).catch(refusedByCommand);
      return (await desk.day('2026-03-05')).deposits.returned;
    },
  },
  {
    id: 'refund-then-balance', given: 'Bill of 1,000.00, paid in full, then the 1,000.00 is refunded: balance to pay',
    reason: 'Money given back is owed again, until the charge itself is taken off.',
    before: () => earlier.balanceIgnoringRefunds({ charges: [1000], paid: [1000] }),
    async now() {
      const desk = await Desk.open();
      const booking = await desk.book('101', '2026-03-05', '2026-03-06');
      const { payment } = await desk.pay(booking, 1000);
      await desk.do('refundPayment', { payment, reason: 'Sample' });
      return (await bill(desk.store, { booking })).totals.balance;
    },
  },
  {
    id: 'equal-payments', given: 'Two guests each pay 75.00 for a towel in one shift: cash received in the daily report',
    reason: 'Every payment counts by itself, also when two look the same.',
    before: () => earlier.receiptsCountingEqualRowsOnce({ payments: [75, 75] }),
    async now() {
      const desk = await Desk.open();
      for (const room of ['101', '102']) {
        const booking = await desk.book(room, '2026-03-05', '2026-03-06');
        await desk.charge(booking, 'Extra towel', 75);
        await desk.pay(booking, 75);
      }
      return (await desk.day('2026-03-05')).cashIn;
    },
  },
  {
    id: 'paid-after-midnight', given: 'The shift of 5 March is still open at 1 AM. 1,500.00 is paid for the night of 7 March: cash received in the report of 5 March',
    reason: 'A payment belongs to the shift that took it, whatever the clock says and whichever night it is for.',
    before: () => earlier.receiptsDatedShiftDayOnly({ payments: [{ day: '2026-03-06', amount: 1500 }], day: '2026-03-05' }),
    async now() {
      const desk = await Desk.open();
      const booking = await desk.book('104', '2026-03-07', '2026-03-08');
      desk.clock('2026-03-06', '01:00', '2026-03-05');
      await desk.pay(booking, 1500);
      return (await desk.day('2026-03-05')).cashIn;
    },
  },
  {
    id: 'cheques-at-closing', given: 'Two cheques, together 5,000.00, in one shift: cheque total kept when the shift is closed',
    reason: 'The amounts of the cheques are added up, not how many there are.',
    before: () => earlier.chequeTotalSaved({ cheques: [3000, 2000] }),
    async now() {
      const desk = await Desk.open();
      const booking = await desk.book('101', '2026-03-05', '2026-03-10');
      for (const [chequeNumber, amount] of [['1', 3000], ['2', 2000]]) await desk.pay(booking, amount, { method: 'Cheque', bank: 'Sample bank', chequeNumber });
      const { shift } = desk.ctx;
      await desk.do('closeShift', { shift, counted: { cash: 0, cheque: 5000 } });
      return (await shiftReport(desk.store, { shift })).saved.expected.cheque;
    },
  },
  {
    id: 'books-of-the-day', given: 'A day with 2,000.00 opening cash and 3,080.00 received, one room to a senior: debits less credits in the books',
    reason: 'Opening cash is not income of the day, so it is left out. An entry is saved only when both sides are equal.',
    before: () => earlier.accountingDebitsLessCredits({ openingCash: 2000, received: [1120, 800, 100, 560, 500], seniorOff: 320, grossCredited: 3400 }),
    async now() {
      const desk = await Desk.open({ openingCash: 2000 });
      const plain = await desk.book('102', '2026-03-05', '2026-03-06');
      const senior = await desk.book('103', '2026-03-05', '2026-03-06', { discount: SENIOR });
      await desk.charge(plain, 'Items', 100);
      await desk.charge(plain, 'Other charge', 560);
      await desk.pay(plain, 1780);
      await desk.pay(senior, 800);
      await desk.do('takeDeposit', { booking: senior, method: 'Cash', amount: 500 });
      await desk.do('closeShift', { shift: desk.ctx.shift, counted: { cash: 5080 } });
      const { lines } = await desk.do('postDay', { date: '2026-03-05' });
      if (lines.length === 0) throw new Error('The day was not posted.');
      return lines.reduce((sum, line) => sum.add(line.Debit).sub(line.Credit), dec(0));
    },
  },
  {
    id: 'stay-over-month-end', given: 'A guest stays the nights of 30 April and 1 May at 1,500.00 each and leaves on 2 May: room revenue of April',
    reason: 'Each night counts in its own month, not all of them on the day the guest leaves.',
    before: () => earlier.revenueOnDayOfLeaving({ nights: [1500, 1500], leaves: '2026-05-02', from: '2026-04-01', to: '2026-04-30' }),
    async now() {
      const desk = await Desk.open({ day: '2026-04-30' });
      await desk.book('104', '2026-04-30', '2026-05-02');
      return (await roomRevenue(desk.store, { from: '2026-04-01', to: '2026-04-30' })).revenue;
    },
  },
];

/** Rows like those of comparePrices, one for each piece of work. */
export async function compareFlows() {
  return Promise.all(FLOWS.map(async ({ id, given, reason, before, now }) => {
    const [a, b] = [dec(before()), dec(await now())];
    return { id, given, earlier: a.toFixed(2), suite: b.toFixed(2), difference: b.sub(a).toFixed(2), same: a.eq(b), reason, sameRule: false };
  }));
}
