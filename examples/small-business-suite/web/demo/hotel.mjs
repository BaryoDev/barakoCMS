// A made-up ten-room hotel with two weeks of guests, made with the same commands the screens use.
import { ACCOUNTS } from '../parts/books/chart.mjs';
import {
  addCharge, applyDiscount, blockRoom, book, cancelBooking, checkIn, checkOut, closeShift, correctCharge, extendStay, markNoShow, moveRoom, openShift, postDay,
  refundPayment, returnDeposit, setRoomState, takeDeposit, takePayment, useDeposit, voidCharge,
} from '../parts/hotel/commands.mjs';
import { bill, shiftReport } from '../parts/hotel/reports.mjs';
import { addDays, today as todayInManila } from '../shell/dates.mjs';

const BUSINESS = {
  Name: 'Sampaguita Street Inn', Address: '18 Sampaguita Street, Tagbilaran City, Bohol', Phone: '038 555 0142', Kind: 'Hotel', PrintFooter: 'Thank you for staying with us.',
  HouseRules: 'Please show an ID when you check in.\nQuiet hours are from 10 PM to 6 AM.\nLost keys are charged.\nNo smoking in the rooms.',
  CheckInTime: '14:00', CheckOutTime: '12:00', LateUntil: '16:00', LateRate: 0.5,
};
const TAX = {
  EffectiveFrom: '2024-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare',
};
const STAFF = [['Liza Ramos', 'Owner'], ['Noel Baguio', 'Supervisor'], ['Carla Dizon', 'Front desk'], ['Jun Abella', 'Front desk'], ['Mercy Olan', 'Housekeeping'], ['Rowena Palma', 'Cashier']];
const METHODS = [['Cash', 'Cash'], ['Card', 'Card', true], ['Cheque', 'Cheque'], ['E-wallet', 'EWallet', true], ['Bank transfer', 'BankTransfer', true], ['Charge to account', 'OnCredit'], ['From deposit', 'FromDeposit']];
const TYPES = [
  ['Standard', 'Guest', 2, 'One double bed, fan and aircon', 1500, 1750, 400], ['Twin', 'Guest', 2, 'Two single beds', 1800, 2100, 400],
  ['Deluxe', 'Guest', 3, 'One queen bed and a balcony', 2400, 2750, 500], ['Family', 'Guest', 5, 'Two double beds and a sofa', 3200, 3900, 500],
  ['Hall', 'Function', 60, 'Function hall on the ground floor', 6000],
];
const ROOMS = [
  ['101', 'Standard'], ['102', 'Standard'], ['103', 'Standard'], ['104', 'Twin'], ['105', 'Twin'], ['201', 'Deluxe'], ['202', 'Deluxe'], ['203', 'Deluxe'], ['204', 'Family'], ['205', 'Family'], ['HALL', 'Hall'],
];
const ITEMS = [
  ['TOWEL', 'Extra towel', 'Service', 'piece', 75, false], ['LAUNDRY', 'Laundry, per kilo', 'Service', 'kilo', 90, true], ['WATER', 'Bottled water', 'Goods', 'bottle', 35, true],
  ['BIKE', 'Bicycle for a day', 'Service', 'day', 250, true], ['VAN', 'Van to the port', 'Service', 'trip', 450, false],
];
const GUESTS = [
  ['Aurelio', 'Bantigue', '0917 555 0101'], ['Marites', 'Colinares', '0918 555 0102'], ['Teodoro', 'Dagohoy', '0919 555 0103'], ['Rosalinda', 'Escano', '0920 555 0104'], ['Benjie', 'Fuentebella', '0921 555 0105'],
  ['Imelda', 'Galorio', '0922 555 0106'], ['Ramil', 'Hinay', '0923 555 0107'], ['Consuelo', 'Ibarra', '0925 555 0108'], ['Dennis', 'Jumawan', '0926 555 0109'], ['Pilar', 'Kintanar', '0927 555 0110'],
  ['Edgardo', 'Labasan', '0928 555 0111'], ['Josefa', 'Macabenta', '0929 555 0112'], ['Rodel', 'Nacario', '0930 555 0113'], ['Cristeta', 'Olandria', '0932 555 0114'], ['Wilfredo', 'Pahang', '0933 555 0115'],
  ['Nenita', 'Quimpo', '0935 555 0116'], ['Alvin', 'Redulla', '0936 555 0117'], ['Lourdes', 'Sumalinog', '0938 555 0118'], ['Gregorio', 'Tumulak', '0939 555 0119'], ['Belen', 'Uy', '0942 555 0120'],
];

const senior = (people, name, id) => ({ kind: 'Senior', people, entitled: 1, ids: [id], names: [name] });
const promo = (percentOff) => ({ kind: 'Promo', percentOff });

// room, first night counted from today, nights, guest, and what is special about the stay.
const STAYS = [
  ['101', -14, 2, 0], ['103', -14, 3, 1, { breakfast: true, pay: 'Card' }], ['105', -14, 1, 2], ['203', -14, 4, 3, { source: 'Online', deposit: 2000 }],
  ['102', -13, 1, 4], ['201', -13, 3, 5, { people: 2, discount: senior(2, 'Imelda Galorio', 'OSCA-20417') }], ['205', -13, 2, 6, { people: 4, extraBeds: 1 }],
  ['104', -12, 2, 7, { pay: 'E-wallet' }], ['202', -12, 1, 8],
  ['101', -11, 3, 9, { source: 'Phone', deposit: 1500, buy: [['BIKE', 1]] }], ['105', -11, 2, 10, { key: 'laundry', payFirst: true, buy: [['LAUNDRY', 4]] }], ['204', -11, 3, 11, { people: 5, breakfast: true, pay: 'Card' }],
  ['102', -10, 4, 12, { pay: 'Bank transfer', source: 'Phone' }], ['202', -10, 2, 13, { source: 'Agent' }],
  ['103', -9, 2, 14, { buy: [['TOWEL', 1]] }], ['201', -9, 1, 15], ['205', -9, 3, 16, { people: 4, source: 'Agent', pay: 'Cheque' }],
  ['104', -8, 3, 17, { discount: { ...senior(1, 'Lourdes Sumalinog', 'OSCA-11893'), kind: 'PWD', ids: ['PWD-07-0021'] } }], ['203', -8, 2, 18, { buy: [['TOWEL', 1]] }],
  ['101', -7, 1, 19], ['201', -7, 4, 0, { discount: promo(10), source: 'Online' }],
  ['103', -6, 3, 9, { key: 'lateCard', people: 2 }], ['105', -6, 2, 2, { key: 'noShow', source: 'Phone', deposit: 1000 }], ['202', -6, 1, 4], ['204', -6, 4, 6, { key: 'early', people: 4 }],
  ['101', -5, 2, 7], ['102', -5, 1, 8], ['203', -5, 3, 10, { key: 'moves', breakfast: true }], ['HALL', -5, 1, 11, { key: 'party', eventName: 'Family reunion', source: 'Phone', deposit: 5000 }],
  ['104', -4, 2, 13], ['202', -4, 5, 5, { key: 'long', people: 2, source: 'Online', deposit: 3000 }], ['205', -4, 1, 3],
  ['102', -3, 1, 14], ['105', -3, 3, 15, { payFirst: true, pay: 'Card' }],
  ['101', -2, 2, 16, { key: 'stays' }], ['201', -2, 2, 17, { discount: [senior(1, 'Lourdes Sumalinog', 'OSCA-11893'), promo(15)] }], ['205', -2, 1, 18, { pay: 'Charge to account' }],
  ['102', -1, 1, 19], ['103', -1, 1, 1], ['203', -1, 3, 12, { people: 2, breakfast: true }],
  ['103', 0, 2, 2, { source: 'Phone' }], ['204', 0, 2, 3, { people: 4, source: 'Online', deposit: 2000 }], ['104', 0, 1, 7, { source: 'Phone', expected: true }],
  ['201', 1, 3, 8, { source: 'Online', deposit: 2400 }], ['102', 1, 1, 9, { source: 'Phone', key: 'cancelled', deposit: 1000 }], ['202', 2, 2, 6, { source: 'Phone' }], ['101', 2, 2, 0, { source: 'Phone' }],
  ['104', 3, 2, 11, { source: 'Agent', also: ['105'], people: 4 }], ['204', 4, 3, 13, { source: 'Online', people: 5 }],
].map(([room, start, nights, guest, more = {}]) => ({ room, start, nights, guest, people: 1, pay: 'Cash', source: 'WalkIn', ...more }));

/** The same ids every time for the same day, so that two builds are alike. */
function idMaker(seed) {
  let state = [...seed].reduce((n, c) => Math.imul(n ^ c.charCodeAt(0), 16777619) >>> 0, 2166136261);
  const next = () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let t = Math.imul(state ^ (state >>> 15), state | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return (t ^ (t >>> 14)) >>> 0;
  };
  return () => {
    const hex = Array.from({ length: 4 }, () => next().toString(16).padStart(8, '0')).join('');
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-4${hex.slice(13, 16)}-a${hex.slice(17, 20)}-${hex.slice(20)}`;
  };
}

/** Adds the sample hotel to a store. Gives the open shift and business date for the screens to start with. */
export async function buildHotel(store, { today = todayInManila(), users = [] } = {}) {
  const desk = new Desk(store, today, users);
  const { clock } = store;
  // Each sample day is written at its own time, as the store checks that a shift is opened for its day.
  if (clock) store.clock = () => desk.ctx.now;
  try {
    await desk.setUp();
    for (let day = -14; day <= 0; day++) await desk.day(day);
  } finally {
    if (clock) store.clock = clock;
  }
  return { shift: desk.ctx.shift, businessDate: today, bookings: Object.fromEntries(desk.keyed) };
}

class Desk {
  constructor(store, today, users) {
    this.store = store;
    this.users = users;
    this.today = today;
    this.stays = STAYS.map((stay) => ({ ...stay }));
    this.keyed = new Map();
    this.guests = new Map();
    this.ctx = { id: idMaker(today), user: { id: store.user?.id ?? 'demo', name: 'Liza Ramos', role: 'Owner' }, shift: null, settings: {} };
    this.at(-15, '08:00');
  }

  date(offset) {
    return addDays(this.today, offset);
  }

  at(offset, time) {
    this.ctx.now = new Date(`${this.date(offset)}T${time}:00+08:00`);
  }

  async run(command, input) {
    const { steps, key, result } = await command(this.store, input, this.ctx);
    if (steps.length > 0) await this.store.batch(steps, { key });
    return result;
  }

  /** Creates what is not there yet, so the sample can be added beside another part's. */
  async fill(type, name, rows) {
    const known = new Map((await this.store.list(type)).map((entry) => [entry.data[name], entry.id]));
    const steps = rows.filter((row) => !known.has(row[name])).map((data) => ({ op: 'create', contentType: type, id: this.ctx.id(), data }));
    for (const step of steps) known.set(step.data[name], step.id);
    for (let i = 0; i < steps.length; i += 100) await this.store.batch(steps.slice(i, i + 100), { key: this.ctx.id() });
    return known;
  }

  async setUp() {
    if ((await this.store.list('business')).length === 0) await this.fill('business', 'Name', [BUSINESS]);
    await this.fill('taxSetting', 'EffectiveFrom', [TAX]);
    await this.fill('account', 'Code', ACCOUNTS.map((account) => ({ ...account })));
    this.staff = await this.fill('staff', 'Name', STAFF.map(([Name, Position], i) => ({ Name, Position, UserId: this.signInOf(Position, i), Role: Position, SignIn: Name.split(' ')[0].toLowerCase() })));
    this.methods = await this.fill('payMethod', 'Name', METHODS.map(([Name, Kind, NeedsReference = false], Sort) => ({ Name, Kind, Sort, NeedsReference })));
    this.types = await this.fill('roomType', 'Name', TYPES.map(([Name, Use, Capacity, Description], Sort) => ({ Name, Use, Capacity, Sort, Description })));
    this.rooms = await this.fill('room', 'Code', ROOMS.map(([Code, type], Sort) => ({ Code, RoomType: this.types.get(type), Floor: Code === 'HALL' ? 'Ground' : `Floor ${Code[0]}`, Sort, Inactive: false })));
    const category = await this.fill('itemCategory', 'Name', [{ Name: 'Guest services', Sort: 1 }]);
    this.items = await this.fill('item', 'Code', ITEMS.map(([Code, Name, Kind, Unit, Price, DiscountEligible]) => ({ Code, Name, Category: category.get('Guest services'), Kind, Unit, Price, TrackStock: false, DiscountEligible, Inactive: false })));
    this.agents = await this.fill('agent', 'Name', [{ Name: 'Loboc River Tours', Percent: 10, Amount: 0, Phone: '038 555 0177' }, { Name: 'Island Van Hire', Percent: 5, Amount: 100, Phone: '038 555 0181' }]);
    this.packages = await this.fill('hotelPackage', 'Name', [{ Name: 'Reunion lunch', Price: 25000, GuestsIncluded: 50, ExtraGuestPrice: 350, Inclusions: 'Hall for a day, lunch, sound system', Inactive: false }]);
    await this.fillRates();
  }

  /** The first of each position is the practice user of that role, and the owner is whoever fills in the sample. */
  signInOf(position, i) {
    if (i === 0 && this.store.user?.id) return this.store.user.id;
    const first = STAFF.findIndex(([, other]) => other === position) === i;
    return (first && this.users.find((user) => user.role === position)?.id) || this.ctx.id();
  }

  /** A shift is opened by its cashier, so that one step is made under their sign-in. */
  async openAs(cashier, input, role = 'Front desk') {
    const [{ user }, { user: desk }] = [this.store, this.ctx];
    const id = this.staff.get(cashier);
    this.store.user = { id: (await this.store.get(id)).data.UserId, name: cashier, roles: [role] };
    this.ctx.user = this.store.user;
    try {
      return await this.run(openShift, { ...input, cashier: id });
    } finally {
      this.store.user = user;
      this.ctx.user = desk;
    }
  }

  async fillRates() {
    if ((await this.store.list('roomRate')).length > 0) return;
    const rates = TYPES.flatMap(([type, use, , , RoomOnly, WithBreakfast, ExtraBed]) => {
      const RoomType = this.types.get(type);
      const normal = { RoomType, Name: 'Normal price', RoomOnly, DefaultFor: RoomType, Inactive: false };
      if (use === 'Function') return [normal];
      return [{ ...normal, WithBreakfast, ExtraBed, ExtraBreakfast: 180 }, { RoomType, Name: 'Long stay', RoomOnly: RoomOnly * 0.9, WithBreakfast: WithBreakfast * 0.9, ExtraBed, ExtraBreakfast: 180, Inactive: false }];
    });
    await this.store.batch(rates.map((data) => ({ op: 'create', contentType: 'roomRate', id: this.ctx.id(), data })), { key: this.ctx.id() });
  }

  async day(offset) {
    this.at(offset, '07:00');
    this.ctx.businessDate = this.date(offset);
    const { shift } = await this.openAs(offset % 2 === 0 ? 'Carla Dizon' : 'Jun Abella', { drawer: 'Front desk', openingCount: { 1000: 2, 500: 2, 100: 15, 50: 6, 20: 10 } });
    this.ctx.shift = shift;

    this.at(offset, '08:30');
    for (const stay of this.stays) if (Math.max(-14, stay.start - 4) === offset && stay.source !== 'WalkIn') await this.make(stay);
    this.at(offset, '10:30');
    for (const stay of this.stays) if (this.leavesOn(stay) === offset && stay.id) await this.leave(stay);
    this.at(offset, '13:00');
    if (offset < 0 || this.stays.some((s) => s.start === 0)) await this.clean(offset);
    this.at(offset, '14:30');
    for (const stay of this.stays) if (stay.start === offset && !stay.expected && stay.key !== 'noShow') await this.arrive(stay);
    this.at(offset, '17:00');
    await this.events[offset]?.call(this);
    if (offset === 0) return this.openOffice();

    this.at(offset, '22:00');
    if (offset === -3) await this.afterMidnight(offset);
    const { expected } = await shiftReport(this.store, { shift });
    const cash = expected.cash + ({ [-9]: -50, [-4]: 20 }[offset] ?? 0);
    await this.run(closeShift, { shift, counted: { ...expected, cash }, note: { [-9]: 'Fifty pesos short, counted twice.', [-4]: 'Twenty pesos over, counted twice.' }[offset] });
    this.ctx.shift = null;
    await this.run(postDay, { date: this.date(offset) });
  }

  /** Whoever tries the practice hotel starts as its owner, and money goes only into one's own drawer. The front desk's is not theirs. */
  async openOffice() {
    this.at(0, '07:10');
    await this.openAs(STAFF[0][0], { drawer: 'Office', openingCount: { 100: 8, 50: 2, 20: 5 } }, 'Owner');
  }

  leavesOn(stay) {
    return stay.start + stay.nights + ({ early: -2, stays: 1 }[stay.key] ?? 0);
  }

  async make(stay, now = false) {
    const [FirstName, LastName, Phone] = GUESTS[stay.guest];
    const rooms = [stay.room, ...(stay.also ?? [])].map((code) => ({ room: this.rooms.get(code), breakfast: stay.breakfast ?? false, extraBeds: stay.extraBeds ?? 0 }));
    const result = await this.run(book, {
      customer: this.guests.has(stay.guest) ? { id: this.guests.get(stay.guest) } : { FirstName, LastName, Phone, Address: 'Tagbilaran City, Bohol' },
      rooms, arrival: this.date(stay.start), departure: this.date(stay.start + stay.nights), adults: stay.people, children: 0, source: stay.source,
      agent: stay.source === 'Agent' ? this.agents.get(stay.start < 0 ? 'Loboc River Tours' : 'Island Van Hire') : null, eventName: stay.eventName, discount: stay.discount,
      deposit: stay.deposit ? { method: this.methods.get('Cash'), amount: stay.deposit } : null, checkInNow: now, idShown: now ? "Driver's licence" : null,
    });
    stay.id = result.booking;
    this.guests.set(stay.guest, result.customer);
    if (stay.key) this.keyed.set(stay.key, stay.id);
  }

  async arrive(stay) {
    if (stay.id) await this.run(checkIn, { booking: stay.id, idShown: 'Passport' });
    else await this.make(stay, true);
    for (const [code, qty] of stay.buy ?? []) await this.run(addCharge, { booking: stay.id, kind: 'Item', item: this.items.get(code), qty });
    if (stay.payFirst) await this.payAll(stay);
  }

  async payAll(stay) {
    const { totals } = await bill(this.store, { booking: stay.id });
    if (totals.depositHeld > 0 && totals.balance > 0) await this.run(useDeposit, { booking: stay.id });
    const left = (await bill(this.store, { booking: stay.id })).totals.balance;
    if (left <= 0) return;
    const reference = ['Card', 'E-wallet', 'Bank transfer'].includes(stay.pay) ? `REF-${1000 + stay.guest * 7 + (stay.start + 14)}` : undefined;
    const cheque = stay.pay === 'Cheque' ? { bank: 'Bohol Savings Bank', chequeNumber: `00${4100 + stay.guest}` } : {};
    const tendered = stay.pay === 'Cash' ? Math.ceil(left / 500) * 500 : undefined;
    await this.run(takePayment, { booking: stay.id, method: this.methods.get(stay.pay), amount: left, tendered, reference, ...cheque });
  }

  async leave(stay) {
    if (stay.key === 'noShow') return;
    if (stay.key === 'lateCard') await this.run(applyDiscount, { booking: stay.id, lines: 'all', discount: senior(2, 'Pilar Kintanar', 'OSCA-30562'), reason: 'Senior ID shown when leaving' });
    if (stay.key === 'laundry') await this.fixLaundry(stay);
    if (stay.key === 'early') await this.payOnly(stay, 6400);
    else await this.payAll(stay);
    await this.run(checkOut, { booking: stay.id });
  }

  payOnly(stay, amount) {
    return this.run(takePayment, { booking: stay.id, method: this.methods.get(stay.pay), amount, tendered: 7000 });
  }

  /** Two kilos were charged as four and the guest had already paid, so the difference is given back. */
  async fixLaundry(stay) {
    const before = await bill(this.store, { booking: stay.id });
    await this.run(correctCharge, { line: before.lines.find((l) => l.Kind === 'Item').id, change: { qty: 2 }, reason: 'Two kilos, not four' });
    await this.run(refundPayment, { payment: before.payments[0].id, amount: 180, reason: 'Laundry charged twice over' });
  }

  async clean(offset) {
    const rooms = ROOMS.map(([code]) => code).filter((code) => this.stays.some((s) => s.id && s.key !== 'noShow' && this.leavesOn(s) === offset && this.roomLeft(s) === code));
    for (const code of rooms) if (offset < 0 || code !== '201') await this.run(setRoomState, { room: this.rooms.get(code), state: 'Clean' });
  }

  roomLeft(stay) {
    return stay.key === 'moves' ? '204' : stay.room;
  }

  booking(key) {
    return this.keyed.get(key);
  }

  events = {
    async [-9]() {
      await this.run(addCharge, { booking: this.stay('102', -10).id, kind: 'Restaurant', description: 'Dinner, order 41', unitPrice: 560 });
    },
    async [-8]() {
      const { lines } = await bill(this.store, { booking: this.stay('102', -10).id });
      await this.run(correctCharge, { line: lines.find((l) => l.Kind === 'Restaurant').id, change: { unitPrice: 460 }, reason: 'One dish was not served' });
      const towel = await this.run(addCharge, { booking: this.stay('203', -8).id, kind: 'Item', item: this.items.get('WATER'), qty: 2 });
      await this.run(voidCharge, { line: towel.line, reason: 'Put on the wrong bill' });
    },
    async [-5]() {
      const noShow = this.booking('noShow');
      await this.run(markNoShow, { booking: noShow, reason: 'Did not arrive and did not answer the phone' });
      await this.run(addCharge, { booking: noShow, kind: 'Other', description: 'Fee for not arriving', unitPrice: 1000 });
      await this.run(useDeposit, { booking: noShow });
      await this.run(addCharge, { booking: this.booking('party'), kind: 'Package', package: this.packages.get('Reunion lunch'), guests: 60 });
      await this.run(takePayment, { booking: this.booking('party'), method: this.methods.get('Bank transfer'), amount: 20000, reference: 'REF-2210' });
    },
    async [-4]() {
      await this.run(moveRoom, { booking: this.booking('moves'), fromRoom: this.rooms.get('203'), toRoom: this.rooms.get('204'), from: this.date(-4), keepPrice: true });
      await this.run(setRoomState, { room: this.rooms.get('203'), state: 'Clean', note: 'Aircon repaired' });
    },
    async [-2]() {
      await this.run(addCharge, { booking: this.booking('long'), kind: 'Item', item: this.items.get('VAN'), qty: 1 });
      await this.run(takeDeposit, { booking: this.booking('long'), method: this.methods.get('E-wallet'), amount: 2000, reference: 'REF-2291' });
    },
    async [-1]() {
      await this.run(extendStay, { booking: this.booking('stays'), departure: this.date(1) });
      await this.run(cancelBooking, { booking: this.booking('cancelled'), reason: 'The trip was put off' });
      await this.run(returnDeposit, { booking: this.booking('cancelled'), reason: 'Cancelled two days ahead' });
    },
    async 0() {
      await this.run(blockRoom, { room: this.rooms.get('205'), from: this.date(0), to: this.date(2), note: 'New water heater' });
      await this.run(addCharge, { booking: this.stay('203', -1).id, kind: 'Restaurant', description: 'Lunch, order 58', unitPrice: 720 });
    },
  };

  stay(room, start) {
    return this.stays.find((s) => s.room === room && s.start === start);
  }

  /** A guest pays at one in the morning, while the evening shift is still open: it counts for the evening's day. */
  async afterMidnight(offset) {
    this.at(offset + 1, '01:10');
    await this.payAll(this.stay('102', -3));
    this.at(offset + 1, '01:30');
  }
}
