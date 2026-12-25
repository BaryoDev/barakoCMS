// The server works a computed field out again for entries it already holds when an edition writes its formula another way, and an amount of last month
// could move by a centavo. This fills a server with weeks of a hotel, a shop and a building job under an earlier edition, upgrades it to the edition
// in this folder and compares every field of every entry. Skipped unless an empty server and the folder of that earlier edition are named.
//   git worktree add /tmp/earlier <commit>
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_BEFORE=/tmp/earlier/examples/small-business-suite SUITE_VAT=<yes or no> SUITE_PASSWORD=<of admin> \
//     node --test tests/upgrade-keeps-amounts-server.test.mjs
// The filling is the slow part. To try several editions on one filling, name SUITE_RECORD=<file>: the first run only fills the server and writes down there
// what it holds. Copy the database, and with the file there each later run only upgrades the server on such a copy.
import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { addDays } from '../web/shell/dates.mjs';

const { SUITE_SERVER, SUITE_BEFORE, SUITE_VAT = 'yes', SUITE_USER = 'admin', SUITE_PASSWORD = '', SUITE_RECORD } = process.env;
const live = { skip: SUITE_SERVER && SUITE_BEFORE ? false : 'SUITE_SERVER or SUITE_BEFORE is not set', timeout: 3600000 };
const HERE = new URL('..', import.meta.url).href;
const isRegistered = SUITE_VAT === 'yes';
const VAT = isRegistered ? 0.12 : 0;
const TODAY = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);
const JOB_DAYS = 28;
const password = `${SUITE_PASSWORD}-staff`;

/** Old fields that may have another value after the upgrade: { 'type.Field': 'why' }. */
const MAY_MOVE = {};

const PEOPLE = [
  ['liza', 'Owner', 'hotel'], ['noel', 'Supervisor', 'hotel'], ['carla', 'Front desk', 'hotel'], ['jun', 'Front desk', 'hotel'], ['mercy', 'Housekeeping', 'hotel'],
  ['nena', 'Owner', 'shop'], ['luis', 'Supervisor', 'shop'], ['joy', 'Cashier', 'shop'], ['ramil', 'Stock clerk', 'shop'], ['rogelio', 'Owner', 'job'],
];

/** The program as it is in one folder. */
async function program(folder) {
  const part = async (path) => import(new URL(path, folder).href);
  const parts = Object.fromEntries(await Promise.all(['books', 'construction', 'hotel', 'inventory', 'pos'].map(async (name) => [name, { ...await part(`web/parts/${name}/commands.mjs`), reports: await part(`web/parts/${name}/reports.mjs`) }])));
  const [{ ApiStore }, { run }, { Server }, { upgradePackage }, { withApproval }, late, shop, { buildHotel }] = await Promise.all([
    'web/engine/api-store.mjs', 'web/engine/run.mjs', 'tools/setup-business.mjs', 'tools/upgrade-package.mjs', 'web/parts/shared/approval.mjs', 'web/parts/shared/late-shift.mjs', 'web/demo/shop.mjs', 'web/demo/hotel.mjs'].map(part));
  const packageDocument = JSON.parse(readFileSync(new URL('package/dist/full.json', folder), 'utf8'));
  return { ...parts, ApiStore, run, Server, upgradePackage, withApproval, ...late, ...shop, buildHotel, packageDocument };
}

/**
 * All sign-ins as one store: whoever is its `user` sends, as the makers of the sample weeks expect. The clock of a real server cannot be put back, so
 * the owner agrees to each shift of an earlier day and to each night given back after it was over.
 */
class Crowd {
  constructor(used, people) {
    Object.assign(this, { used, people, sent: 0 });
    for (const name of ['list', 'get', 'preview', 'definition', 'can', 'update']) this[name] = (...given) => this.now[name](...given);
  }

  static async signIn(used, names = PEOPLE.map(([name]) => name)) {
    const people = new Map();
    for (const name of names) {
      const store = new used.ApiStore({ baseUrl: SUITE_SERVER, packageDocument: used.packageDocument, timeoutMs: 120000 });
      await store.login(`${name}@staff.invalid`, password);
      people.set(name, store);
    }
    return Object.assign(new Crowd(used, people), { now: people.get(names[0]) });
  }

  as(name) {
    this.now = this.people.get(name);
    return this;
  }

  get user() { return this.now.user; }

  set user({ id }) {
    this.now = [...this.people.values()].find((store) => store.user.id === id) ?? assert.fail(`Nobody has the sign-in ${id}.`);
  }

  async batch(given, { key = randomUUID() } = {}) {
    const steps = [];
    for (const step of given) steps.push(...await this.fitted(step, given));
    this.sent++;
    return this.now.batch(steps, { key });
  }

  async fitted(step, all) {
    const { data, contentType, transition } = step;
    if (contentType === 'taxSetting') return [{ ...step, data: { ...data, VatRegistered: isRegistered } }];
    if (contentType === 'staff' && data.UserId && ![...this.people.values()].some((store) => store.user.id === data.UserId)) return [{ ...step, data: { ...data, UserId: this.people.get('jun').user.id } }];
    if (contentType === 'shift' && !data.Approval && data.BusinessDate < addDays(TODAY, -1)) return [{ ...step, data: { ...data, Approval: await this.agreed('LateShift', step.id, data.BusinessDate) } }];
    if (transition !== 'Release' || data.ReleaseApproval) return [step];
    const night = (await this.now.get(step.id));
    const { EndedOn } = data;
    if (night?.type !== 'roomNight' || !night.data.Booking || night.data.Night >= addDays(TODAY, -1)) return [step];
    assert.ok(all.length > 0 && EndedOn);
    return [{ ...step, data: { ...data, ReleaseApproval: await this.agreed('Bill', night.data.Booking, EndedOn) } }];
  }

  async agreed(Action, Subject, BusinessDate) {
    const boss = this.people.get('rogelio');
    this.boss ??= (await boss.list('staff')).find((row) => row.data.UserId === boss.user.id).id;
    const id = randomUUID();
    await boss.batch([{ op: 'create', contentType: 'approval', id, data: { Action, Subject, ApprovedBy: this.boss, Reason: 'Entered later', BusinessDate } }], { key: randomUUID() });
    return id;
  }

  /** Runs commands as one person on one day. What needs an approval gets it from `boss`. */
  worker(name, { day = TODAY, shift = null, boss = null } = {}) {
    const store = this.people.get(name);
    const ctx = () => ({ now: day === TODAY ? new Date() : this.used.manila(day, 17), businessDate: day, user: store.user, shift, settings: {}, id: randomUUID });
    const give = boss && { give: (steps) => this.people.get(boss).batch(steps, { key: randomUUID() }) };
    return async (command, input) => {
      this.sent++;
      return (await this.used.run(store, this.used.withApproval(command, give), input, ctx())).result;
    };
  }
}

// --- The weeks before the upgrade

async function install(before) {
  const admin = await new before.Server(SUITE_SERVER).signIn(SUITE_USER, SUITE_PASSWORD);
  const document = before.packageDocument;
  const plan = await admin.call('POST', '/api/config/packages/plan', { document });
  assert.equal(plan.package.state, 'none', 'The server must be empty.');
  await admin.call('POST', '/api/config/packages/install', { document, expectHash: plan.package.hash });
  const roles = await admin.call('GET', '/api/tenants/members/roles');
  for (const [name, role] of PEOPLE) {
    const { id } = (roles.items ?? roles).find((row) => row.name === role);
    const { userId } = await admin.call('POST', '/api/tenants/members', { email: `${name}@staff.invalid`, roleIds: [id] });
    await admin.call('POST', `/api/users/${userId}/password`, { newPassword: password });
  }
}

const usersOf = (crowd, business) => PEOPLE.filter(([, , at]) => at === business).map(([name, role]) => ({ ...crowd.people.get(name).user, role, roles: [role] }));

/** A chance with odd amounts, so that every rounding comes by. */
function chanceOf(before) {
  const luck = before.dice(4711);
  const money = (from, to) => luck.whole(from * 100, to * 100) / 100;
  // VAT inside of 12 percent of these ends in exactly half a centavo, where two ways to write one formula part.
  const half = (from, to) => (14 + 28 * luck.whole(Math.ceil(from * 100 / 28), Math.floor(to * 100 / 28))) / 100;
  return { ...luck, money, half };
}

/** A house from the quotation to the ninth billing, with four costs a day: VAT inside, VAT added, none, and one taken back. */
async function buildJob(before, crowd, luck) {
  const { books, construction } = before;
  const at = (offset) => crowd.worker('rogelio', { day: addDays(TODAY, offset) });
  crowd.as('rogelio');
  const create = (contentType, data) => ({ op: 'create', contentType, id: randomUUID(), data });
  const hardware = create('supplier', { Name: 'Hardware' });
  await crowd.batch([
    hardware,
    create('business', { Name: 'Sample Holdings', Kind: 'Office' }),
    create('taxSetting', { EffectiveFrom: '2024-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' }),
    create('staff', { Name: 'Rogelio Tampus', Position: 'Owner', UserId: crowd.user.id }),
  ]);
  let run = at(-JOB_DAYS);
  await run(books.setUpChart, {});
  await run(books.openingBalances, { lines: [{ account: '1050', debit: 900000 }] });
  const workers = [];
  for (const dayRate of [612.35, 787.45]) workers.push((await run(construction.addWorker, { name: `Worker ${dayRate}`, trade: 'Mason', dayRate })).id);
  const { id: project } = await run(construction.createProject, { name: 'House in Dao', customer: { LastName: 'Salvaleon', FirstName: 'Marivic' } });
  const item = (index) => ({ division: 'Masonry', description: `Work ${index}`, unit: 'sq m', qty: luck.whole(101, 2999) / 100, material: luck.money(90, 900), labour: luck.money(40, 400), subcontract: index % 4 === 0 ? luck.money(10, 99) : 0 });
  const { id: quoted, items } = await run(construction.createEstimate, { project, items: Array.from({ length: 16 }, (_, index) => item(index)), overheadRate: 0.083, contingencyRate: 0.03, profitRate: 0.117 });
  await run(construction.sendEstimate, { estimate: quoted });
  await run(construction.acceptEstimate, { estimate: quoted, retentionRate: 0.1, advanceRate: 0.15 });
  await run(construction.billAdvance, { project });

  const amounts = (await Promise.all(items.map((id) => crowd.get(id)))).map(({ data }) => data.Amount);
  const toDate = (percents) => percents.reduce((sum, percent, index) => sum + Math.round(amounts[index] * percent), 0);
  const billed = [items.map(() => 0)];
  const kept = { project, costs: [], bills: [], collected: [] };
  const bill = async () => {
    const before = billed.at(-1);
    const next = () => before.map((percent) => Math.min(95, Math.round((percent + luck.money(1, 12)) * 100) / 100));
    let percents = next();
    // Also a billing whose VAT ends in half a centavo, as half() gives for a price.
    for (let tries = 0; tries < 500 && (toDate(percents) - toDate(before)) % 28 !== 14; tries++) percents = next();
    billed.push(percents);
    kept.bills.push((await run(construction.billProgress, { project, percents: items.map((id, index) => ({ item: id, percent: percents[index] })) })).id);
  };
  for (let offset = 1 - JOB_DAYS; offset <= 0; offset++) {
    run = at(offset);
    const buy = async (more) => (await run(construction.addCost, { project, kind: 'Material', description: 'Cement', supplier: hardware.id, qty: luck.whole(1, 400) / 10, unit: 'bag', rate: luck.money(3, 480), paidFrom: 'Payable', ...more })).id;
    const day = [await buy({ vatRate: VAT }), await buy({ vatRate: VAT, priceIncludesVat: false }), await buy({ vatRate: 0, paidFrom: 'Bank' }), await buy({ vatRate: VAT, qty: 1, rate: luck.half(3, 480), kind: 'Equipment' })];
    if (offset % 3 === 0) await run(construction.reverseCost, { cost: day.splice(luck.whole(0, 3), 1)[0], reason: 'Sent back' });
    kept.costs.push(...day);
    await run(construction.addLabourDay, { project, rows: workers.map((worker, index) => ({ worker, workItem: items[index] })) });
    if (offset % 3 === 0) await bill();
    if (offset % 9 === 0) {
      const { totals } = await construction.reports.contractLedger(crowd.as('rogelio'), { project });
      kept.collected.push((await run(construction.collect, { project, amount: Math.round(totals.owed * 40) / 100, withheld: luck.money(1, 90), method: 'BankTransfer', reference: `R-${-offset}` })).id);
      await run(construction.cancelEntry, { entry: kept.bills.pop(), reason: 'Counted wrong' });
      billed.pop();
      await bill();
      const extra = await run(construction.createEstimate, { project, kind: 'Variation', items: [item(100 - offset), { ...item(200 - offset), qty: -1.37 }] });
      await run(construction.sendEstimate, { estimate: extra.id });
      await run(construction.acceptEstimate, { estimate: extra.id });
    }
    await run(construction.postDay, {});
  }
  const pay = (more) => run(books.payVoucher, { payee: 'Corner store', purpose: 'Water', account: '6050', paidFrom: '1050', amount: luck.money(20, 900), ...more });
  kept.vouchers = [(await pay()).id, (await pay()).id, (await pay()).id];
  kept.entry = (await run(books.postEntry, { description: 'Put in', lines: [{ account: '1050', debit: 1234.56 }, { account: '3010', credit: 1234.56 }] })).id;
  return kept;
}

/** The two weeks of the sample shop, then a busy day of odd weights, prices, reductions and goods that come back in parts. */
async function runShop(before, crowd, luck) {
  const { inventory, pos } = before;
  const known = await before.buildShop(crowd.as('nena'), { today: TODAY, users: usersOf(crowd, 'shop') });
  const owner = crowd.worker('nena');
  const till = crowd.worker('joy', { shift: known.shift, boss: 'nena' });
  const boss = known.staff.Owner;
  const [office] = await crowd.as('nena').list('shift', { where: { Drawer: 'Office' }, state: 'Open' });
  await crowd.worker('nena', { shift: office.id })(pos.closeShift, { shift: office.id, counted: { cash: 1000 } });
  const add = async (name, unit, more) => (await owner(inventory.addItem, { code: name, name, unit, price: luck.money(11, 130), cost: luck.money(5, 60), discountEligible: true, opening: { qty: 400 }, ...more })).id;
  const goods = [await add('Loose sugar', 'kilo'), await add('Dried fish', 'kilo', { vat: 'Exempt' }), await add('Syrup', 'bottle'), await add('Nails', 'kilo'), await add('Vitamins', 'piece', { price: luck.half(11, 130) })];
  const qtyOf = (index) => (index === 2 || index === 4 ? luck.whole(2, 9) : luck.whole(3, 60) / 8);
  const kept = { shift: known.shift, receipts: [], sales: [], payments: [] };

  const supplier = (await owner(inventory.addSupplier, { name: 'Wholesaler', chargesVat: true })).id;
  for (let count = 0; count < 24; count++) {
    const chosen = [count % 5, (count + 2) % 5];
    const lines = chosen.map((index) => ({ item: goods[index], qty: qtyOf(index) + 4, unitCost: luck.money(3, 66), ...(luck.chance(0.6) && { amountOff: luck.money(0, 9) }), ...(index === 4 && { qty: 5, unitCost: luck.half(3, 66), amountOff: 0 }) }));
    const { id } = await owner(inventory.receiveDelivery, { supplier, supplierInvoice: `SI-${count}`, includesVat: !isRegistered || count % 2 === 0, lines });
    const [line] = (await crowd.list('receiptLine', { where: { Receipt: id } }));
    if (count % 2 === 0) for (const qty of [1, 1.25, 0.5].slice(0, luck.whole(1, 3))) await owner(inventory.returnToSupplier, { receipt: id, reason: 'Wet', lines: [{ line: line.id, qty: chosen.some((index) => index === 2 || index === 4) ? 1 : qty }] });
    kept.receipts.push(id);
    if (count % 4 === 1) kept.payments.push((await owner(inventory.paySupplier, { supplier, receipt: id, method: known.methods.Cheque, amount: luck.money(5, 20), chequeNumber: `9${count}` })).id);
  }

  const reductions = [undefined, { kind: 'Senior', id: 'OSCA-1', name: 'Lourdes Tabada' }, { kind: 'PWD', id: 'PWD-1', name: 'Arnel Cubero' }, { kind: 'Promo', percentOff: 7.5, reason: 'Fiesta' }, { kind: 'Promo', amountOff: 3.33, reason: 'Fiesta' }];
  // Edition 0.3.33 asked for an approval of a centavo too little on some percentages, and then refused its own sale. The customer takes another weight.
  const sell = async (count, tries = 9) => {
    const lines = [count % 5, (count + 1) % 5, (count + 3) % 5].map((index) => ({ item: goods[index], qty: qtyOf(index) }));
    try {
      return await till(pos.sell, { lines, discount: reductions[Math.floor(count / 5) % 5], approvedBy: boss, payments: [{ method: known.methods.Cash }] });
    } catch (error) {
      if (tries === 0 || !/at least this amount/.test(error.message)) throw error;
      return sell(count, tries - 1);
    }
  };
  for (let count = 0; count < 40; count++) {
    const { id } = await sell(count);
    if (count % 2 === 0) {
      const sold = await crowd.list('saleLine', { where: { Sale: id } });
      for (let part = luck.whole(1, 2); part > 0; part--) await till(pos.returnGoods, { sale: id, reason: 'Spoiled', approvedBy: boss, lines: sold.slice(0, 2).map((line) => ({ line: line.id, qty: [goods[2], goods[4]].includes(line.data.Item) ? 1 : 0.125 })), refunds: [{ method: known.methods.Cash }] });
    }
    kept.sales.push(id);
  }
  return kept;
}

/** The two weeks of the sample hotel, then charges, corrections and reductions on the bills of the guests in the house. */
async function runHotel(before, crowd, luck) {
  const { hotel, books } = before;
  const { shift, bookings } = await before.buildHotel(crowd.as('liza'), { today: TODAY, users: usersOf(crowd, 'hotel') });
  const run = crowd.worker('liza', { shift });
  const kept = { shift, bookings, charges: [], payments: [] };
  const guests = [bookings.long, bookings.stays];
  const offers = [{ kind: 'Promo', percentOff: 12.5 }, { kind: 'Senior', people: 3, entitled: 1, ids: ['OSCA-7'], names: ['Pilar Kintanar'] }, { kind: 'PWD', people: 2, entitled: 1, ids: ['PWD-7'], names: ['Rodel Nacario'] }];
  for (let count = 0; count < 45; count++) {
    const booking = guests[count % 2];
    const { line } = await run(hotel.addCharge, { booking, kind: 'Restaurant', description: `Order ${count}`, unitPrice: count % 2 === 0 ? luck.half(40, 900) : luck.money(40, 900), qty: luck.whole(1, 4), ...(count % 3 === 0 && { discount: offers[(count / 3) % 3] }) });
    if (count % 5 === 1) await run(hotel.correctCharge, { line, change: { unitPrice: luck.money(30, 700) }, reason: 'Not served' });
    else if (count % 5 === 2) await run(hotel.voidCharge, { line, reason: 'Wrong bill' });
    else kept.charges.push(line);
  }
  const methods = Object.fromEntries((await crowd.as('liza').list('payMethod')).map(({ id, data }) => [data.Kind, id]));
  for (const amount of [1111.11, 222.22]) kept.payments.push((await run(hotel.takePayment, { booking: bookings.long, method: methods.Cash, amount })).payment);
  kept.deposit = (await run(books.depositToBank, { amount: 432.1 })).id;
  return kept;
}

// --- What is recorded

async function everyEntry(store, types) {
  const found = {};
  for (const type of types) {
    const rows = await store.list(type);
    assert.equal(rows.total ?? rows.length, rows.length, `${type} was not read whole`);
    if (rows.length > 0) found[type] = Object.fromEntries(rows.map(({ id, state, data }) => [id, { state, data }]));
  }
  return JSON.parse(JSON.stringify(found));
}

/** The reports of the whole time and of some of its days, as plain figures. */
async function everyReport(used, crowd, { job, shop }) {
  const store = crowd.as('liza');
  const ctx = { now: new Date(), businessDate: TODAY, user: store.user, shift: null, settings: {}, id: randomUUID };
  const all = { from: addDays(TODAY, -60), to: TODAY };
  const named = {
    books: { trialBalance: all, incomeStatement: all, balanceSheet: { to: TODAY }, cashBook: all, journalList: all, vatSummary: all, voucherList: { ...all, all: true }, depositList: { ...all, all: true } },
    construction: { contractLedger: job, receivables: { date: TODAY }, budgetVsActual: job, costLedger: job, labourSummary: job, projectSummary: job, projectList: {}, daysToPost: { to: TODAY } },
    hotel: { roomRevenue: all, salesByKind: all, discountRegister: all, voidRegister: all, agentCommission: all, bookingsBySource: all, guestLedger: { date: TODAY }, salesByBooking: all, customerAccounts: { date: TODAY }, shiftReport: { shift: shop.hotelShift } },
    inventory: { stockOnHand: {}, valuation: {}, checkStock: {}, adjustments: all, purchasesBySupplier: all, purchasesByItem: all, payables: {} },
    pos: { receivables: {}, layaways: {}, salesByDay: all, salesByCategory: all, salesByCashier: all, salesByItem: all, profitByItem: all, hourlySales: all, salesByMeans: all, discountRegister: all, returnsAndVoids: all, shiftReport: { shift: shop.shift } },
  };
  const found = {};
  const keep = async (part, name, options, title = `${part}.${name}`) => { found[title] = await used[part].reports[name](store, options, ctx); };
  for (const [part, reports] of Object.entries(named)) for (const [name, options] of Object.entries(reports)) await keep(part, name, options);
  for (const date of [-12, -9, -8, -5, -2, 0].map((offset) => addDays(TODAY, offset))) {
    for (const part of ['hotel', 'pos']) await keep(part, 'dayReport', { date }, `${part}.dayReport of ${date}`);
    await keep('books', 'trialBalance', { from: date, to: date }, `books.trialBalance of ${date}`);
  }
  found['inventory.payables'] = toSuppliers(found['inventory.payables']);
  // Earlier editions said whether a list was cut off. Since 0.3.49 a report is whole or refuses.
  return JSON.parse(JSON.stringify(found, (key, value) => (key === 'capped' ? undefined : value)));
}

/** What is owed to the suppliers by name. Since 0.3.52 the report also has what names none, and booksHold compares its total with the books. */
function toSuppliers({ rows, totals }) {
  const named = rows.filter((row) => row.supplier);
  return { rows: named, totals: Object.fromEntries(Object.keys(totals).map((key) => [key, centavos(named, key) / 100])) };
}

/** Where `is` lacks or changes something of `was`. What is only in `is` is new, and allowed. */
function changesIn(was, is, path = '') {
  if (was === null || typeof was !== 'object') return was === (is ?? null) || (was === null && is === undefined) ? [] : [{ path, was, is }];
  if (is === null || typeof is !== 'object') return [{ path, was, is }];
  const more = Array.isArray(was) && was.length !== is.length ? [{ path: `${path}.length`, was: was.length, is: is.length }] : [];
  return [...more, ...Object.keys(was).flatMap((key) => changesIn(was[key], is[key], `${path}.${key}`))];
}

/**
 * What the reports of before say in the words of today, worked out from what was recorded. Two things changed on purpose: since 0.3.49 `paid` of a
 * booking has the refunds taken off, with `received` for what it was before, and a reduction on a corrected charge names who approved the first one.
 */
function inTodaysWords({ reports, entries }) {
  const said = structuredClone(reports);
  const sales = said['hotel.salesByBooking'];
  if (sales.totals.received === undefined) for (const row of [...sales.rows, sales.totals]) Object.assign(row, { received: row.paid, paid: Math.round((row.paid - row.refunds) * 100) / 100 });
  const lineOf = (id) => entries.folioLine[id]?.data;
  for (const row of said['hotel.discountRegister'].rows) {
    let line = lineOf(row.id);
    while (!line.ApprovedBy && lineOf(line.Replaces)?.DiscountKind === row.kind) line = lineOf(line.Replaces);
    if (row.approvedBy === '' && line.ApprovedBy) row.approvedBy = entries.staff[line.ApprovedBy].data.Name;
  }
  return said;
}

/** The fields that moved: { 'type.Field': [{ id, was, is }] }. */
function movedFields(was, is) {
  const moved = {};
  const add = (name, change) => (moved[name] ??= []).push(change);
  for (const [type, entries] of Object.entries(was)) for (const [id, { state, data }] of Object.entries(entries)) {
    const now = is[type]?.[id];
    if (!now) add(`${type} is gone`, { id });
    else {
      if (now.state !== state) add(`${type} state`, { id, was: state, is: now.state });
      for (const [field, value] of Object.entries(data)) for (const { was: before, is: after } of changesIn(value, now.data[field] ?? null)) add(`${type}.${field}`, { id, was: before, is: after });
    }
  }
  for (const [type, entries] of Object.entries(is)) for (const id of Object.keys(entries)) if (!was[type]?.[id]) add(`${type} is more`, { id });
  return moved;
}

const told = (moved) => Object.entries(moved).map(([name, list]) => `${name}: ${list.length}, such as ${JSON.stringify(list[0]).slice(0, 300)}`).join('\n');

// --- The work after the upgrade

const centavos = (rows, field) => rows.reduce((sum, row) => sum + Math.round((row[field] ?? 0) * 100), 0);

const rowsOf = (crowd) => async (type, where) => (await crowd.list(type, { where })).map(({ id, state, data }) => ({ id, state, ...data }));

// Everything of one kind is taken back, and what is taken back is exactly what was there.
async function finishJob({ books, construction }, crowd, job) {
  const rows = rowsOf(crowd.as('rogelio'));
  const builder = crowd.worker('rogelio');
  for (const cost of job.costs) await builder(construction.reverseCost, { cost, reason: 'Sent back' });
  const costs = (await rows('projectCost', { Project: job.project })).filter((row) => row.Kind !== 'Labour');
  assert.ok(costs.length >= 8 * JOB_DAYS);
  for (const field of ['Amount', 'InputVat', 'Cost', 'Paid']) assert.equal(centavos(costs, field), 0, field);
  for (const entry of [...job.bills, ...job.collected].reverse()) await builder(construction.cancelEntry, { entry, reason: 'Counted wrong' });
  const all = await rows('projectEntry', { Project: job.project });
  const progress = new Set(all.filter((row) => row.Kind === 'Progress').map((row) => row.id));
  const billed = all.filter((row) => progress.has(row.id) || progress.has(row.Cancels));
  assert.ok(progress.size >= 10 && billed.length === 2 * progress.size);
  for (const field of ['Gross', 'Vat', 'Income', 'Retention', 'NetBilled']) assert.equal(centavos(billed, field), 0, field);
  for (const voucher of job.vouchers) await builder(books.voidVoucher, { voucher, reason: 'Twice' });
  await builder(books.reverseEntry, { entry: job.entry, reason: 'Twice' });
}

async function finishShop({ inventory, pos }, crowd, shop) {
  const rows = rowsOf(crowd.as('nena'));
  const [owner, till] = [crowd.worker('nena'), crowd.worker('joy', { shift: shop.shift, boss: 'nena' })];
  const boss = (await rows('staff')).find((row) => row.Position === 'Owner' && row.UserId === crowd.people.get('nena').user.id).id;
  for (const payment of shop.payments) await owner(inventory.voidSupplierPayment, { payment, reason: 'Wrong cheque' });
  for (const receipt of shop.receipts) {
    const lines = await rows('receiptLine', { Receipt: receipt });
    const left = [];
    for (const line of lines) {
      const back = (await rows('receiptLine', { ReturnOf: line.id })).reduce((sum, row) => sum + row.Qty, 0);
      left.push({ line: line.id, qty: line.Qty + back });
    }
    await owner(inventory.returnToSupplier, { receipt, reason: 'All of it', lines: left });
    for (const line of lines) {
      const both = [line, ...await rows('receiptLine', { ReturnOf: line.id })];
      assert.ok(both.length >= 2);
      assert.equal(both.reduce((sum, row) => sum + row.Qty, 0), 0);
      for (const field of ['InputVat', 'NetCost', 'LineTotal']) assert.equal(centavos(both, field), 0, `${field} of ${line.id}`);
    }
  }
  const cash = (await rows('payMethod')).find((row) => row.Kind === 'Cash').id;
  // Every second sale was given back in part before the upgrade.
  const voided = shop.sales.filter((_, index) => index % 4 === 1);
  for (const sale of shop.sales) {
    if (voided.includes(sale)) await owner(pos.voidSale, { sale, reason: 'Rang up twice', voidedBy: boss });
    else await till(pos.returnGoods, { sale, reason: 'The rest', approvedBy: boss, lines: 'all', refunds: [{ method: cash }] });
  }
  const lines = await rows('saleLine');
  const whole = lines.filter((line) => shop.sales.includes(line.Sale) && !voided.includes(line.Sale));
  assert.equal(whole.length, 90);
  for (const line of whole) {
    const both = [line, ...lines.filter((row) => row.ReturnOf === line.id)];
    assert.ok(both.length >= 2);
    for (const field of ['VatAmount', 'VatableSales', 'ExemptSales', 'LineTotal']) assert.equal(centavos(both, field), 0, `${field} of ${line.id}`);
  }
}

async function finishHotel({ books, hotel: commands }, crowd, { shift, bookings, charges, payments, deposit }) {
  const rows = rowsOf(crowd.as('liza'));
  const desk = crowd.worker('liza', { shift });
  for (const [index, line] of charges.entries()) {
    if (index % 2 === 0) await desk(commands.voidCharge, { line, reason: 'Wrong bill' });
    else await desk(commands.correctCharge, { line, change: { qty: 1, unitPrice: 0.01 }, reason: 'Not served' });
  }
  // A charge of today is voided. One of an earlier day is taken back by another line, also on the bill of a guest who already left.
  const old = (await rows('booking')).filter((booking) => booking.state === 'CheckedOut').map(({ id }) => id);
  assert.ok(old.length > 20);
  for (const booking of old) await desk(commands.reopenBooking, { booking, reason: 'Look at it again' });
  const before = (await rows('folioLine')).filter((line) => line.state === 'Posted' && old.includes(line.Booking) && line.BusinessDate < TODAY);
  const takenBack = new Set(before.map((line) => line.TakesBack));
  const standing = before.filter((line) => !line.TakesBack && !takenBack.has(line.id));
  assert.ok(standing.length > 40);
  for (const line of standing) await desk(commands.voidCharge, { line: line.id, reason: 'All of it' });
  const written = await rows('folioLine');
  assert.equal(written.filter((line) => charges.includes(line.id) && line.state === 'Voided').length, charges.length);
  for (const line of standing) {
    const both = [line, ...written.filter((row) => row.TakesBack === line.id)];
    assert.equal(both.length, 2);
    for (const field of ['VatAmount', 'VatableSales', 'ExemptSales', 'LineTotal']) assert.equal(centavos(both, field), 0, `${field} of ${line.id}`);
  }
  await desk(commands.voidPayment, { payment: payments[0], reason: 'Typed twice' });
  await desk(commands.refundPayment, { payment: payments[1], amount: 222.22, reason: 'Too much' });
  await desk(books.voidDeposit, { deposit, reason: 'Not brought' });
  const { bill } = commands.reports;
  const { totals } = await bill(crowd.as('liza'), { booking: bookings.stays });
  const cash = (await rows('payMethod')).find((row) => row.Kind === 'Cash').id;
  if (totals.balance > 0) await desk(commands.takePayment, { booking: bookings.stays, method: cash, amount: totals.balance });
  // Whether tonight is still to be paid by a guest who leaves today is up to the edition.
  const leave = () => desk(commands.checkOut, { booking: bookings.stays });
  await leave().catch(async (error) => {
    const amount = Number(/PHP ([\d,.]+) was paid too much/.exec(error.message)?.[1].replaceAll(',', '') ?? assert.fail(error));
    const { payments } = await bill(crowd.as('liza'), { booking: bookings.stays });
    await desk(commands.refundPayment, { payment: payments.find((row) => row.Kind === 'Payment' && row.Amount >= amount).id, amount, reason: 'Leaves earlier' });
    await leave();
  });
  assert.equal((await crowd.get(bookings.stays)).state, 'CheckedOut');
}

async function booksHold(now, crowd) {
  const { books, construction, hotel, inventory, pos } = now;
  const store = crowd.as('liza');
  const run = crowd.worker('liza');
  for (const post of [hotel.postDay, pos.postDay, inventory.postDay, construction.postDay]) await run(post, { date: TODAY });
  const { rows, totals, balanced } = await books.reports.trialBalance(store, { to: TODAY });
  assert.ok(balanced && totals.debits > 100000);
  const held = (code) => Math.round(rows.filter((row) => String(row.code) === code).reduce((sum, row) => sum + row.debit - row.credit, 0) * 100) / 100;
  const ctx = { now: new Date(), businessDate: TODAY, user: store.user, shift: null, settings: {}, id: randomUUID };
  const guests = await hotel.reports.guestLedger(store, { date: TODAY }, ctx);
  const { rows: wrong, checked } = await inventory.reports.checkStock(store);
  assert.ok(checked > 10);
  assert.deepEqual([wrong, held('1210')], [[], (await inventory.reports.valuation(store)).total]);
  assert.equal(held('1110'), guests.totals.balance);
  assert.equal(-held('2010'), (await inventory.reports.payables(store, { date: TODAY }, ctx)).totals.total);
}

test(`Entries from before the upgrade keep every amount${isRegistered ? '' : ' where the business is not registered for VAT'}`, live, async (t) => {
  const [before, now] = [await program(pathToFileURL(`${SUITE_BEFORE}/`)), await program(HERE)];
  assert.notEqual(before.packageDocument.package.version, now.packageDocument.package.version);
  const types = Object.keys(before.packageDocument.contentTypes);
  let record = SUITE_RECORD && existsSync(SUITE_RECORD) ? JSON.parse(readFileSync(SUITE_RECORD, 'utf8')) : null;
  if (!record) {
    await install(before);
    const crowd = await Crowd.signIn(before);
    const luck = chanceOf(before);
    const kept = {};
    for (const [name, work] of [['job', buildJob], ['shop', runShop], ['hotel', runHotel]]) {
      const began = Date.now();
      kept[name] = await work(before, crowd, luck);
      t.diagnostic(`${name}: ${crowd.sent} batches so far, ${Math.round((Date.now() - began) / 1000)} s`);
    }
    kept.shop.hotelShift = kept.hotel.shift;
    record = { kept, entries: await everyEntry(crowd.as('liza'), types), reports: await everyReport(before, crowd, kept) };
    if (SUITE_RECORD) return writeFileSync(SUITE_RECORD, JSON.stringify(record));
  }
  const fields = Object.values(record.entries).flatMap((entries) => Object.values(entries)).reduce((sum, { data }) => sum + Object.keys(data).length, 0);
  assert.ok(fields > 20000, `${fields} fields`);
  for (const type of ['projectCost', 'projectEntry', 'estimateItem', 'receiptLine', 'saleLine', 'folioLine', 'stockLevel', 'stockMove', 'journal']) assert.ok(Object.keys(record.entries[type] ?? {}).length > 20, type);

  const admin = await new now.Server(SUITE_SERVER).signIn(SUITE_USER, SUITE_PASSWORD);
  const plan = await admin.call('POST', '/api/config/packages/plan', { document: now.packageDocument });
  const began = Date.now();
  await now.upgradePackage(admin, now.packageDocument, plan, { tell: () => {} });
  t.diagnostic(`upgraded ${fields} fields in ${Math.round((Date.now() - began) / 1000)} s`);

  const crowd = await Crowd.signIn(now);
  const moved = movedFields(record.entries, await everyEntry(crowd.as('liza'), types));
  for (const name of Object.keys(MAY_MOVE)) delete moved[name];
  await t.test('No old field has another value', () => assert.equal(told(moved), ''));
  await t.test('The reports of those days are the same', async () => assert.equal(told(Object.groupBy(changesIn(inTodaysWords(record), await everyReport(now, crowd, record.kept)), ({ path }) => path.split('.').slice(1, 3).join('.'))), ''));
  for (const [name, finish] of [['job', finishJob], ['shop', finishShop], ['hotel', finishHotel]]) await t.test(`What the ${name} stored can be voided, given back and finished, to the centavo`, () => finish(now, crowd, record.kept[name]));
  await t.test('The books still balance and agree with the bills and the stock', () => booksHold(now, crowd));
});
