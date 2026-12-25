// A made-up neighbourhood store, sold from through the same commands the screens use, so its stock, drawer and books agree. The same `today` always
// gives the same store.
import { ACCOUNTS } from '../parts/books/chart.mjs';
import { addDays } from '../shell/dates.mjs';
import * as pos from '../parts/pos/commands.mjs';
import * as inventory from '../parts/inventory/commands.mjs';
import { create, has, listAll } from '../parts/inventory/commands/common.mjs';
import { balanceDue, supplierBills } from '../parts/inventory/payables.mjs';
import { drawerFigures } from '../parts/pos/reports/shift.mjs';
import { withApproval } from '../parts/shared/approval.mjs';

const SHOP_DAYS = 14;

const item = (code, name, category, unit, price, cost, opening, reorder, supplier, more = {}) => ({ code, name, category, unit, price, cost, opening, reorder, supplier, ...more });
const BASIC = { basic: true };
const OFTEN = { often: true };
const FRESH = { exempt: true, basic: true };

const ITEMS = [
  item('RIC-01', 'Rice, regular milled', 'Rice and sugar', 'kilo', 52, 44, 150, 40, 'grains', { ...FRESH, ...OFTEN }),
  item('RIC-02', 'Rice, well milled', 'Rice and sugar', 'kilo', 58, 49.5, 120, 30, 'grains', { ...FRESH, ...OFTEN }),
  item('RIC-03', 'Rice, glutinous', 'Rice and sugar', 'kilo', 88, 74, 20, 5, 'grains', FRESH),
  item('SUG-01', 'Sugar, brown', 'Rice and sugar', 'kilo', 78, 66, 40, 10, 'grains', { ...BASIC, ...OFTEN }),
  item('SUG-02', 'Sugar, white', 'Rice and sugar', 'kilo', 92, 79, 30, 8, 'grains', BASIC),
  item('MON-01', 'Mung beans', 'Rice and sugar', 'kilo', 110, 92, 15, 4, 'grains', FRESH),
  item('SAL-01', 'Salt, iodized 1 kg', 'Rice and sugar', 'pack', 28, 21.5, 24, 6, 'grocer', BASIC),
  item('CAN-01', 'Sardines in tomato sauce 155 g', 'Canned goods', 'can', 26, 21.4, 96, 24, 'grocer', { ...BASIC, ...OFTEN }),
  item('CAN-02', 'Corned beef 150 g', 'Canned goods', 'can', 42, 35.2, 60, 15, 'grocer', { ...BASIC, ...OFTEN }),
  item('CAN-03', 'Tuna flakes in oil 155 g', 'Canned goods', 'can', 38, 31.5, 48, 12, 'grocer', BASIC),
  item('CAN-04', 'Meat loaf 150 g', 'Canned goods', 'can', 29, 23.8, 36, 10, 'grocer', BASIC),
  item('CAN-05', 'Evaporated milk 370 ml', 'Canned goods', 'can', 44, 37.6, 36, 10, 'grocer', BASIC),
  item('CAN-06', 'Condensed milk 300 ml', 'Canned goods', 'can', 56, 47.8, 24, 6, 'grocer', BASIC),
  item('NOO-01', 'Instant noodles, chicken 55 g', 'Noodles', 'pack', 11, 8.9, 144, 36, 'grocer', { ...BASIC, ...OFTEN }),
  item('NOO-02', 'Instant pancit canton 60 g', 'Noodles', 'pack', 17, 13.8, 96, 24, 'grocer', { ...BASIC, ...OFTEN }),
  item('NOO-03', 'Dried bihon 500 g', 'Noodles', 'pack', 48, 39.5, 20, 5, 'grocer', BASIC),
  item('OIL-01', 'Cooking oil 1 liter', 'Cooking needs', 'bottle', 96, 82, 36, 10, 'grocer', { ...BASIC, ...OFTEN }),
  item('OIL-02', 'Soy sauce 385 ml', 'Cooking needs', 'bottle', 24, 18.9, 36, 10, 'grocer', OFTEN),
  item('OIL-03', 'Cane vinegar 385 ml', 'Cooking needs', 'bottle', 21, 16.4, 36, 10, 'grocer', OFTEN),
  item('OIL-04', 'Banana ketchup 320 g', 'Cooking needs', 'bottle', 34, 27.6, 24, 6, 'grocer'),
  item('OIL-05', 'Seasoning granules 8 g', 'Cooking needs', 'sachet', 5, 3.7, 120, 30, 'grocer', OFTEN),
  item('EGG-01', 'Egg, medium', 'Fresh', 'piece', 9, 7.4, 180, 60, 'farm', { ...FRESH, ...OFTEN }),
  item('FRE-01', 'Red onion', 'Fresh', 'kilo', 140, 112, 12, 3, 'farm', FRESH),
  item('FRE-02', 'Garlic', 'Fresh', 'kilo', 150, 121, 10, 3, 'farm', FRESH),
  item('FRE-03', 'Dried fish, small', 'Fresh', 'kilo', 320, 262, 6, 2, 'farm', { exempt: true }),
  item('DAI-01', 'Cheese spread 220 g', 'Fresh', 'jar', 98, 81, 12, 3, 'grocer'),
  item('DAI-02', 'Margarine 100 g', 'Fresh', 'cup', 32, 25.8, 24, 6, 'grocer'),
  item('BRE-01', 'Sliced bread', 'Fresh', 'loaf', 68, 56, 20, 6, 'farm', { ...BASIC, ...OFTEN }),
  item('DRI-01', 'Cola 1.5 liter', 'Drinks', 'bottle', 78, 65, 48, 12, 'drinks', OFTEN),
  item('DRI-02', 'Cola 290 ml', 'Drinks', 'bottle', 18, 13.6, 96, 24, 'drinks', OFTEN),
  item('DRI-03', 'Bottled water 500 ml', 'Drinks', 'bottle', 15, 10.2, 96, 24, 'drinks', { ...BASIC, ...OFTEN }),
  item('DRI-04', 'Three-in-one coffee 20 g', 'Drinks', 'sachet', 9, 6.8, 200, 50, 'grocer', { ...BASIC, ...OFTEN }),
  item('DRI-05', 'Chocolate malt drink 24 g', 'Drinks', 'sachet', 12, 9.3, 100, 25, 'grocer', OFTEN),
  item('DRI-06', 'Powdered juice, orange 19 g', 'Drinks', 'sachet', 14, 10.9, 60, 15, 'grocer'),
  item('DRI-07', 'Beer 330 ml', 'Drinks', 'bottle', 52, 43, 72, 24, 'drinks', OFTEN),
  item('DRI-08', 'Powdered milk 33 g', 'Drinks', 'sachet', 16, 12.9, 80, 20, 'grocer', BASIC),
  item('SNA-01', 'Cheese crackers 28 g', 'Snacks', 'pack', 9, 6.9, 100, 25, 'grocer', OFTEN),
  item('SNA-02', 'Fish crackers 100 g', 'Snacks', 'pack', 22, 17.2, 60, 15, 'grocer', OFTEN),
  item('SNA-03', 'Butter cookies 30 g', 'Snacks', 'pack', 8, 5.9, 80, 20, 'grocer'),
  item('SNA-04', 'Hard candy, 50 pieces', 'Snacks', 'pack', 46, 36.5, 15, 4, 'grocer'),
  item('SNA-05', 'Peanuts, garlic 40 g', 'Snacks', 'pack', 12, 8.6, 60, 15, 'grocer'),
  item('SNA-06', 'Chocolate wafer 20 g', 'Snacks', 'piece', 7, 5.1, 80, 20, 'grocer', OFTEN),
  item('HOU-01', 'Laundry bar soap 130 g', 'Household', 'bar', 18, 14.2, 72, 18, 'grocer', { ...BASIC, ...OFTEN }),
  item('HOU-02', 'Laundry powder 70 g', 'Household', 'sachet', 13, 10.1, 120, 30, 'grocer', { ...BASIC, ...OFTEN }),
  item('HOU-03', 'Dishwashing liquid 250 ml', 'Household', 'bottle', 58, 46.5, 24, 6, 'grocer'),
  item('HOU-04', 'Bleach 500 ml', 'Household', 'bottle', 34, 26.4, 20, 5, 'grocer'),
  item('HOU-05', 'LED bulb 9 W', 'Household', 'piece', 95, 68, 20, 5, 'hardware'),
  item('HOU-06', 'Batteries AA, pair', 'Household', 'pack', 48, 35, 24, 6, 'hardware'),
  item('HOU-07', 'Extension cord 3 m', 'Household', 'piece', 245, 182, 6, 2, 'hardware'),
  item('HOU-08', 'Electric fan, desk 12 inch', 'Household', 'piece', 1290, 980, 3, 1, 'hardware'),
  item('HOU-09', 'Candles, pack of 6', 'Household', 'pack', 36, 27, 30, 8, 'hardware', BASIC),
  item('HOU-10', 'Matches, 10 boxes', 'Household', 'pack', 20, 14.5, 30, 8, 'hardware'),
  item('PER-01', 'Bath soap 90 g', 'Personal care', 'bar', 38, 30.4, 48, 12, 'grocer', { ...BASIC, ...OFTEN }),
  item('PER-02', 'Shampoo 12 ml', 'Personal care', 'sachet', 8, 5.8, 200, 50, 'grocer', OFTEN),
  item('PER-03', 'Toothpaste 50 g', 'Personal care', 'tube', 52, 41.6, 24, 6, 'grocer', OFTEN),
  item('PER-04', 'Sanitary napkins, 8 pads', 'Personal care', 'pack', 44, 35.1, 24, 6, 'grocer'),
  item('PER-05', 'Diapers, medium', 'Personal care', 'piece', 13, 10.2, 120, 30, 'grocer', OFTEN),
  item('MED-01', 'Paracetamol 500 mg', 'Medicine', 'tablet', 5.6, 3.2, 200, 50, 'pharma', { medicine: true, often: true }),
  item('MED-02', 'Cetirizine 10 mg', 'Medicine', 'tablet', 11.2, 6.5, 100, 25, 'pharma', { medicine: true }),
  item('MED-03', 'Cough syrup 60 ml', 'Medicine', 'bottle', 112, 78, 12, 4, 'pharma', { medicine: true }),
  item('MED-04', 'Oral rehydration salts, pack of 5', 'Medicine', 'pack', 67.2, 48, 12, 4, 'pharma', { medicine: true }),
  item('SER-01', 'Photocopy, one page', 'Services', 'page', 3, 0.8, undefined, undefined, undefined, { kind: 'Service', often: true }),
  item('SER-02', 'Phone charging, one hour', 'Services', 'hour', 10, 1.5, undefined, undefined, undefined, { kind: 'Service' }),
];

/** code, name of the unit, how many of the item it holds, its own price */
const UNITS = [
  ['RIC-01', 'sack of 25', 25, 1250], ['RIC-02', 'sack of 25', 25, 1400], ['NOO-01', 'box of 24', 24, 250], ['CAN-01', 'case of 48', 48, 1180], ['DRI-02', 'case of 24', 24, 410],
  ['DRI-07', 'case of 24', 24, 1180], ['EGG-01', 'tray of 30', 30, 255], ['DRI-04', 'pack of 10', 10, 85],
];

const SUPPLIERS = [
  { key: 'grains', Name: 'Loboc Rice Trading', Contact: 'Mang Isko', Phone: '038 555 0110', TermsDays: 7, ChargesVat: false },
  { key: 'grocer', Name: 'Bohol Grocers Supply', Contact: 'Ms. Alma Reyes', Phone: '038 555 0123', TermsDays: 30, ChargesVat: true },
  { key: 'farm', Name: 'San Roque Farm Produce', Contact: 'Aling Pacing', Phone: '0917 555 0188', TermsDays: 0, ChargesVat: false },
  { key: 'drinks', Name: 'Tagbilaran Beverage Sales', Contact: 'Jun Galon', Phone: '038 555 0177', TermsDays: 15, ChargesVat: true },
  { key: 'hardware', Name: 'Chocolate Hills Hardware', Contact: 'Bert Uy', Phone: '038 555 0166', TermsDays: 30, ChargesVat: true },
  { key: 'pharma', Name: 'Visayas Medicine Depot', Contact: 'Dr. Lim', Phone: '038 555 0155', TermsDays: 30, ChargesVat: true },
];

const CUSTOMERS = [
  { key: 'carinderia', LastName: 'Digal', FirstName: 'Marites', Company: 'Marites Carinderia', Phone: '0918 555 0101', CreditLimit: 5000 },
  { key: 'school', LastName: 'Office', Company: 'San Roque Elementary School', Phone: '038 555 0190', CreditLimit: 10000 },
  { key: 'ofw', LastName: 'Pacatang', FirstName: 'Rowena', Phone: '0920 555 0133' },
  { key: 'neighbour', LastName: 'Lumain', FirstName: 'Tonyo', Phone: '0919 555 0144', CreditLimit: 1000 },
];

/** Numbers and ids that look random and are the same every time. */
export function dice(seed) {
  let state = seed >>> 0;
  const next = () => {
    state = (state + 0x6d2b79f5) >>> 0;
    let mixed = Math.imul(state ^ (state >>> 15), state | 1);
    mixed ^= mixed + Math.imul(mixed ^ (mixed >>> 7), mixed | 61);
    return ((mixed ^ (mixed >>> 14)) >>> 0) / 4294967296;
  };
  const hex = (length) => Array.from({ length }, () => Math.floor(next() * 16).toString(16)).join('');
  return {
    whole: (from, to) => from + Math.floor(next() * (to - from + 1)),
    pick: (list) => list[Math.floor(next() * list.length)],
    chance: (share) => next() < share,
    id: () => `${hex(8)}-${hex(4)}-4${hex(3)}-a${hex(3)}-${hex(12)}`,
  };
}

export async function submit(store, command, input, ctx) {
  const { steps, key, result } = await command(store, input, ctx);
  if (steps.length > 0) await store.batch(steps, { key });
  return result;
}

/** Does work under the sign-in of `user`. Many of the rules look at who is asking. */
export async function workAs(store, user, work) {
  const before = store.user;
  store.user = user;
  try { return await work(); } finally { store.user = before; }
}

async function createAll(store, steps) {
  for (let from = 0; from < steps.length; from += 100) await store.batch(steps.slice(from, from + 100));
}

export const manila = (day, hour, minute = 0) => new Date(`${day}T${String(hour).padStart(2, '0')}:${String(minute).padStart(2, '0')}:00+08:00`);

const signInOf = (users, position) => users.find((user) => [user.role, ...(user.roles ?? [])].includes(position))?.id;

/** What a shop needs before its first sale: settings, tax rates, ways to pay, staff, places and accounts. Gives the ids by name. `users` are the sign-ins to link to the staff, by their role. */
export async function setUpShop(store, { day, id, vat = true, belowZero = 'Warn', users = [] }) {
  const steps = [];
  const add = (type, data) => {
    steps.push(create(type, id(), data));
    return steps.at(-1).id;
  };
  const [existing] = await listAll(store, 'business');
  if (!existing) add('business', {
    Name: 'Aling Nena General Store', Address: '14 Mabini Street, Barangay San Roque, Loboc, Bohol', Phone: '038 555 0142', TaxId: '000-000-000-000', Kind: 'Shop', PrintFooter: 'Thank you. Please keep this slip for returns within 7 days.',
  });
  if ((await listAll(store, 'taxSetting')).length === 0) {
    add('taxSetting', { EffectiveFrom: `${day.slice(0, 4) - 1}-01-01`, VatRegistered: vat, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' });
  }
  const methods = Object.fromEntries((await listAll(store, 'payMethod')).map((m) => [m.Kind, m.id]));
  const ways = [['Cash', 'Cash'], ['GCash', 'EWallet', true], ['Card', 'Card', true], ['Cheque', 'Cheque'], ['Bank transfer', 'BankTransfer', true], ['On account', 'OnCredit']];
  ways.forEach(([Name, Kind, NeedsReference = false], index) => { methods[Kind] ??= add('payMethod', { Name, Kind, Sort: index + 1, NeedsReference }); });
  const staff = Object.fromEntries([['Nena Bautista', 'Owner'], ['Luis Amper', 'Supervisor'], ['Joy Salcedo', 'Cashier'], ['Ramil Ocampo', 'Stock clerk']]
    .map(([Name, Position]) => [Position, add('staff', { Name, Position, UserId: signInOf(users, Position), Role: Position, SignIn: Name.split(' ')[0].toLowerCase() })]));
  const store1 = add('location', { Name: 'Store', Kind: 'Store', Address: '14 Mabini Street' });
  const warehouse = add('location', { Name: 'Stock room', Kind: 'Warehouse', Address: 'Behind the store' });
  add('stockSetting', { BelowZero: belowZero, Location: store1 });
  if (has(store, 'shopSetting')) add('shopSetting', { Location: store1, BasicRate: 0.05, BasicWeeklyCap: 2500, BasicKinds: 4, OverCredit: 'Approve', CreditDays: 15 });
  if (has(store, 'account')) {
    const known = new Set((await listAll(store, 'account')).map((row) => row.Code));
    for (const account of ACCOUNTS.filter((row) => !known.has(row.Code))) add('account', { ...account });
  }
  await createAll(store, steps);
  return { methods, staff, store: store1, warehouse };
}

async function addGoods(store, { id, places }) {
  const steps = [];
  const add = (type, data) => {
    steps.push(create(type, id(), data));
    return steps.at(-1).id;
  };
  const categories = new Map([...new Set(ITEMS.map((item) => item.category))].map((Name, index) => [Name, add('itemCategory', { Name, Sort: index + 1 })]));
  const items = new Map();
  for (const [index, item] of ITEMS.entries()) {
    const itemId = add('item', {
      Code: item.code, Barcode: item.kind === 'Service' ? undefined : `200000${String(index + 1).padStart(6, '0')}`, Name: item.name, Category: categories.get(item.category), Kind: item.kind ?? 'Goods',
      Unit: item.unit, Price: item.price, Cost: item.cost, TrackStock: item.kind !== 'Service', ReorderLevel: item.reorder, DiscountEligible: Boolean(item.medicine),
    });
    items.set(item.code, { ...item, id: itemId });
    if (item.exempt || item.basic) add('itemTerms', { Item: itemId, Vat: item.exempt ? 'Exempt' : 'Vatable', BasicGoods: Boolean(item.basic) });
  }
  for (const [code, Name, Factor, Price] of UNITS) add('itemUnit', { Item: items.get(code).id, Name, Factor, Price });
  const suppliers = new Map(SUPPLIERS.map(({ key, ...data }) => [key, add('supplier', data)]));
  const customers = new Map(CUSTOMERS.map(({ key, ...data }) => [key, add('customer', data)]));
  await createAll(store, steps);
  return { ...places, items, suppliers, customers };
}

/** Everything a day of the demo needs at hand. */
class Shop {
  constructor(store, known, luck, people) {
    Object.assign(this, { store, known, luck, people, sales: [], shift: null });
  }

  at(day, hour, minute) {
    this.ctx = { now: manila(day, hour, minute), businessDate: day, shift: this.shift, settings: {}, id: this.luck.id };
    return this;
  }

  /** What needs an approval gets it from the owner. */
  run(command, input, role = 'Cashier') {
    const user = this.people[role];
    const owner = { give: (steps) => workAs(this.store, this.people.Owner, () => this.store.batch(steps)) };
    return workAs(this.store, user, () => submit(this.store, withApproval(command, role === 'Owner' ? null : owner), input, { ...this.ctx, user }));
  }

  manage(command, input) {
    return this.run(command, input, 'Owner');
  }

  line(code, qty, more = {}) {
    return { item: this.known.items.get(code).id, qty, ...more };
  }

  pay(kind, amount, more = {}) {
    return { method: this.known.methods[kind], amount, ...more };
  }

  get boss() {
    return this.known.staff.Owner;
  }
}

function basket(shop) {
  const { luck } = shop;
  const often = ITEMS.filter((item) => item.often);
  const chosen = new Map();
  for (let i = luck.pick([1, 1, 2, 2, 3, 3, 4, 6]); i > 0; i--) {
    const item = luck.chance(0.6) ? luck.pick(often) : luck.pick(ITEMS);
    const most = item.unit === 'kilo' ? 5 : Math.max(1, Math.min(4, Math.floor(80 / item.price)));
    chosen.set(item.code, shop.line(item.code, item.unit === 'kilo' && luck.chance(0.4) ? luck.whole(1, 6) / 2 : luck.whole(1, most)));
  }
  return [...chosen.values()];
}

/** Cash is handed over in whole notes. */
const notes = (total) => [20, 50, 100, 200, 500, 1000].find((note) => note >= total) ?? Math.ceil(total / 500) * 500;

async function sellOne(shop, lines, more = {}) {
  const { luck } = shop;
  const { totals } = await pos.quote(shop.store, { lines, ...more }, shop.ctx);
  const roll = luck.whole(1, 100);
  const payments = roll > 88 && totals.total >= 150 ? [shop.pay('EWallet', undefined, { reference: `GC${luck.whole(10000000, 99999999)}` })]
    : roll > 84 && totals.total >= 300 ? [shop.pay('Card', undefined, { reference: `AP${luck.whole(100000, 999999)}` })]
      : [shop.pay('Cash', undefined, { tendered: notes(totals.total) })];
  const sale = await shop.run(pos.sell, { lines, payments, ...more });
  shop.sales.push(sale.id);
  return sale;
}

const SPECIAL_DAYS = {
  1: async (shop) => {
    await sellOne(shop, [shop.line('MED-01', 10), shop.line('MED-03', 1)], { discount: { kind: 'Senior', id: 'OSCA-10231', name: 'Lourdes Tabada' } });
    await shop.run(pos.sell, { lines: [shop.line('RIC-01', 25), shop.line('CAN-01', 6)], customer: shop.known.customers.get('carinderia'), payments: [shop.pay('OnCredit')] });
  },
  2: async (shop) => {
    const lines = [shop.line('RIC-01', 5), shop.line('CAN-01', 6), shop.line('CAN-02', 4), shop.line('NOO-01', 10), shop.line('HOU-01', 2)];
    await sellOne(shop, lines, { discount: { kind: 'Senior', id: 'OSCA-10874', name: 'Pedro Amora' } });
    const wrong = await sellOne(shop, [shop.line('DRI-01', 3)]);
    await shop.manage(pos.voidSale, { sale: wrong.id, reason: 'Rang up the wrong size.', voidedBy: shop.boss });
  },
  4: async (shop) => {
    const sale = await sellOne(shop, [shop.line('HOU-05', 2), shop.line('PER-02', 1)]);
    const lines = await listAll(shop.store, 'saleLine', { where: { Sale: sale.id } });
    const line = lines.find((row) => row.Item === shop.known.items.get('HOU-05').id);
    await shop.run(pos.returnGoods, { sale: sale.id, reason: 'Does not light.', approvedBy: shop.boss, lines: [{ line: line.id, qty: 1, damaged: true }], refunds: [shop.pay('Cash')] });
    await shop.run(pos.sell, { lines: [shop.line('RIC-02', 25)], customer: shop.known.customers.get('school'), payments: [shop.pay('Cash', 500), shop.pay('OnCredit')] });
  },
  6: async (shop) => {
    shop.layaway = (await shop.run(pos.startLayaway, { customer: shop.known.customers.get('ofw'), lines: [shop.line('HOU-08', 1), shop.line('HOU-07', 2)], pickUpBy: addDays(shop.ctx.businessDate, 10), deposit: shop.pay('Cash', 500) })).id;
    await shop.run(pos.collect, { customer: shop.known.customers.get('carinderia'), method: shop.known.methods.Cash, amount: 800, tendered: 1000 });
  },
  8: async (shop) => {
    await sellOne(shop, [shop.line('MED-02', 8), shop.line('MED-04', 1), shop.line('DRI-03', 1)], { discount: { kind: 'PWD', id: 'PWD-07-12-0045', name: 'Arnel Cubero' } });
    await sellOne(shop, [shop.line('SNA-01', 12), shop.line('DRI-01', 6)], { approvedBy: shop.boss, discount: { kind: 'Promo', percentOff: 5, reason: 'Fiesta promo' } });
  },
  10: async (shop) => {
    await shop.run(pos.addLayawayDeposit, { sale: shop.layaway, ...shop.pay('EWallet', 400, { reference: 'GC55120987' }) });
    await shop.run(pos.sell, { lines: [shop.line('RIC-01', 50), shop.line('OIL-01', 6)], customer: shop.known.customers.get('carinderia'), payments: [shop.pay('OnCredit')], approvedBy: shop.boss });
  },
  12: async (shop) => {
    await shop.run(pos.releaseLayaway, { sale: shop.layaway, payments: [shop.pay('Cash')] });
    await shop.run(pos.collect, { customer: shop.known.customers.get('school'), ...shop.pay('Cheque', undefined, { bank: 'Loboc Rural Bank', chequeNumber: '000418' }) });
  },
};

/** Whatever has gone down is ordered back up to what the shop started with. */
async function order(shop) {
  const levels = new Map((await listAll(shop.store, 'stockLevel', { where: { Location: shop.known.store } })).map((row) => [row.Item, row.Balance]));
  const missing = (item) => Math.ceil(item.opening - (levels.get(item.id) ?? 0));
  const short = [...shop.known.items.values()].filter((item) => item.supplier && missing(item) >= item.opening / 6);
  const orders = [];
  for (const key of new Set(short.map((item) => item.supplier))) {
    const lines = short.filter((item) => item.supplier === key).slice(0, 20).map((item) => ({ item: item.id, qty: missing(item) }));
    orders.push((await shop.manage(inventory.createOrder, { supplier: shop.known.suppliers.get(key), location: shop.known.store, lines, orderedBy: shop.known.staff['Stock clerk'], approvedBy: shop.boss })).id);
  }
  return orders;
}

async function receive(shop, orders, { partly }) {
  const waiting = [];
  for (const [index, id] of orders.entries()) {
    const lines = await listAll(shop.store, 'purchaseLine', { where: { Order: id } });
    const received = (await listAll(shop.store, 'receiptLine')).filter((row) => lines.some((line) => line.id === row.OrderLine));
    const left = lines.map((line) => ({ orderLine: line.id, qty: line.Qty - received.filter((row) => row.OrderLine === line.id).reduce((sum, row) => sum + row.Qty, 0) }));
    const now = partly && index === 0 ? left.map((line) => ({ ...line, qty: Math.floor(line.qty / 2) })) : left;
    const done = await shop.manage(inventory.receiveDelivery, { order: id, lines: now, supplierInvoice: `DR-${shop.luck.whole(1000, 9999)}-${shop.ctx.businessDate.slice(8)}`, receivedBy: shop.known.staff['Stock clerk'] });
    if (!done.orderComplete) waiting.push(id);
    shop.receipts.push(done.id);
  }
  return waiting;
}

const STOCK_DAYS = {
  2: async (shop) => { shop.waiting = await order(shop); },
  3: async (shop) => { shop.waiting = await receive(shop, shop.waiting, { partly: true }); },
  4: async (shop) => { shop.waiting = await receive(shop, shop.waiting, { partly: false }); },
  5: async (shop) => {
    await shop.manage(inventory.adjustStock, { location: shop.known.store, reason: 'Expired', lines: [shop.line('SNA-03', -3), shop.line('DAI-02', -2)] });
    await shop.manage(inventory.transferStock, { from: shop.known.warehouse, to: shop.known.store, lines: [shop.line('RIC-01', 50)], staff: shop.known.staff['Stock clerk'] });
  },
  7: async (shop) => { shop.waiting = await order(shop); },
  8: async (shop) => {
    shop.waiting = await receive(shop, shop.waiting, { partly: false });
    const supplier = shop.known.suppliers.get('grains');
    const balance = balanceDue(await supplierBills(shop.store, { supplier }));
    await shop.manage(inventory.paySupplier, { supplier, ...shop.pay('Cheque', balance.toNumber(), { bank: 'Loboc Rural Bank', chequeNumber: '100231' }) });
  },
  9: async (shop) => {
    const supplier = shop.known.suppliers.get('grocer');
    const line = (await listAll(shop.store, 'receiptLine', { where: { Supplier: supplier } })).find((row) => row.Qty >= 10);
    await shop.manage(inventory.returnToSupplier, { receipt: line.Receipt, reason: 'Dented on arrival.', lines: [{ line: line.id, qty: 2 }] });
    await shop.manage(inventory.paySupplier, { supplier, ...shop.pay('Cash', 1000), fromDrawer: true, note: 'Part payment to the driver' });
  },
  11: async (shop) => {
    const codes = ['CAN-01', 'CAN-02', 'NOO-01', 'NOO-02', 'DRI-01', 'DRI-02', 'SNA-01', 'SNA-02', 'HOU-01', 'PER-01'];
    const levels = new Map((await listAll(shop.store, 'stockLevel', { where: { Location: shop.known.store } })).map((row) => [row.Item, row.Balance]));
    const off = { 'CAN-02': -1, 'SNA-01': -3, 'DRI-02': 1 };
    const lines = codes.map((code) => ({ item: shop.known.items.get(code).id, counted: Math.max(0, levels.get(shop.known.items.get(code).id) + (off[code] ?? 0)) }));
    const count = await shop.manage(inventory.recordCount, { location: shop.known.store, countedBy: shop.known.staff['Stock clerk'], note: 'Front shelves', lines });
    await shop.manage(inventory.postCount, { count: count.id });
    shop.waiting = await order(shop);
  },
  12: async (shop) => { shop.waiting = await receive(shop, shop.waiting, { partly: false }); },
};

async function oneDay(shop, day, number, { last }) {
  const { luck } = shop;
  shop.shift = null;
  shop.shift = (await shop.at(day, 7).run(pos.openShift, { drawer: 'Store', cashier: shop.known.staff.Cashier, openingCash: 2000, businessDate: day })).id;
  shop.at(day, 7, 30);
  await STOCK_DAYS[number]?.(shop);
  const many = luck.whole(12, 18);
  for (let i = 0; i < many; i++) {
    shop.at(day, 8 + Math.floor((i * 11) / many), luck.whole(0, 59));
    await sellOne(shop, basket(shop));
    if (i === 9) await SPECIAL_DAYS[number]?.(shop);
  }
  if (last) {
    await shop.run(pos.parkTicket, { label: 'Lady in the blue dress', lines: [shop.line('DRI-02', 2), shop.line('SNA-02', 3)] });
    // Whoever tries the practice store starts as its owner, and a customer's payment goes only into one's own drawer.
    await shop.at(day, 7, 10).manage(pos.openShift, { drawer: 'Office', cashier: shop.boss, openingCount: { 100: 8, 50: 2, 20: 5 }, businessDate: day });
    return;
  }
  const [shift] = (await listAll(shop.store, 'shift', { where: { BusinessDate: day } })).filter((row) => row.id === shop.shift);
  const { expected } = await drawerFigures(shop.store, shift);
  const off = { 3: -5, 9: 20 }[number] ?? 0;
  const note = { [-5]: 'Five pesos short, counted twice.', 20: 'Twenty pesos over, counted twice.' }[off];
  shop.at(day, 19, 30);
  // The note takes one id more than a closing without one. That one comes from other dice, so what is sold afterwards stays the same.
  const [ids, spare] = [[shop.luck.id(), shop.luck.id()], dice(number)];
  shop.ctx.id = () => ids.shift() ?? spare.id();
  await shop.run(pos.closeShift, { shift: shop.shift, counted: { ...expected, cash: Math.round((expected.cash + off) * 100) / 100 }, note });
  shop.ctx.id = shop.luck.id;
  if (has(shop.store, 'journal')) {
    await shop.manage(pos.postDay, { date: day });
    await shop.manage(inventory.postDay, { date: day });
  }
}

/** Fills an empty store with two weeks of business that ends today, with today's shifts of the cashier and the owner still open. */
export async function buildShop(store, { today, users = [] }) {
  const luck = dice(20260704);
  const people = Object.fromEntries(['Owner', 'Cashier'].map((role) => [role, users.find((user) => user.role === role) ?? { id: `sample-${role.toLowerCase()}`, name: role, role, roles: [role] }]));
  const start = addDays(today, 1 - SHOP_DAYS);
  const places = await setUpShop(store, { day: start, id: luck.id, users: [...Object.values(people), ...users] });
  const known = await workAs(store, people.Owner, () => addGoods(store, { id: luck.id, places }));
  const shop = Object.assign(new Shop(store, known, luck, people), { receipts: [], waiting: [] });
  const { clock } = store;
  // Each sample day is written at its own time, as a shift is opened only for the day it is.
  store.clock = () => shop.ctx.now;
  try { return await fillDays(shop, start); } finally { store.clock = clock; }
}

async function fillDays(shop, start) {
  const { known } = shop;
  shop.at(start, 6);
  const stocked = [...known.items.values()].filter((item) => item.opening);
  for (let from = 0; from < stocked.length; from += 25) {
    await shop.manage(inventory.enterOpeningStock, { location: known.store, lines: stocked.slice(from, from + 25).map((item) => ({ item: item.id, qty: item.opening, unitCost: item.cost })) });
  }
  await shop.manage(inventory.enterOpeningStock, { location: known.warehouse, lines: [shop.line('RIC-01', 100, { unitCost: 44 }), shop.line('HOU-08', 2, { unitCost: 980 })] });
  for (let number = 0; number < SHOP_DAYS; number++) await oneDay(shop, addDays(start, number), number, { last: number === SHOP_DAYS - 1 });
  return { ...known, shift: shop.shift, sales: shop.sales.length };
}
