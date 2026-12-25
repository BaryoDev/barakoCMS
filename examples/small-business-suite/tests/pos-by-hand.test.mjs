// What the store refuses when somebody at the till writes the entries by hand, without the screens.
import test from 'node:test';
import assert from 'node:assert/strict';
import { evaluateRules } from '../web/engine/rules.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { owedOnAccount } from '../web/parts/shared/credit.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { Hotel } from './hotel-helper.mjs';
import { levelId } from '../web/parts/inventory/commands/common.mjs';
import { PEOPLE, openShop, packageDocument, refuses } from './pos-helper.mjs';

const id = () => crypto.randomUUID();
const FITS = /way to pay does not fit/;
const step = (entry, transition, data) => ({ op: 'transition', id: entry, transition, data });

async function shopWith(more) {
  const shop = await openShop({ goods: { fan: { price: 1120, cost: 700, opening: 10 } }, ...more });
  shop.send = (steps, bills = []) => {
    shop.store.user = shop.user;
    return shop.store.batch(inTurn({ id }, { bills, shifts: [shop.shift] }, steps), { key: id() });
  };
  let place = 100;
  shop.money = (data) => ({ op: 'create', contentType: 'payment', id: id(), data: {
    Kind: 'Payment', MethodKind: 'Cash', Method: shop.methods[data.MethodKind ?? 'Cash'], Amount: 1120, Shift: shop.shift, BusinessDate: shop.day, PaidAt: shop.clock.now.toISOString(), Seq: place++, ...data,
  } });
  shop.buyer = async (limit) => shop.add('customer', { LastName: 'Cruz', FirstName: 'Lea', CreditLimit: limit });
  return shop;
}

test('An account is not paid off on credit, and nothing more is put on a finished sale', async () => {
  const shop = await shopWith();
  const customer = await shop.buyer(5000);
  const { id: sale } = await shop.sell([shop.line('fan', 1)], { customer, payments: [shop.pay('OnCredit')] });
  const paid = (data) => shop.send([shop.money({ MethodKind: 'OnCredit', Customer: customer, ...data })], [sale, customer]);
  await refuses(paid({ Kind: 'OnAccount', Sale: sale }), /sale is finished/);
  await refuses(paid({ Kind: 'OnAccount' }), FITS);
  await refuses(paid({ Kind: 'Payment' }), /booking or the sale/);
  assert.equal((await owedOnAccount(shop.store, customer)).owed.toNumber(), 1120);
  await shop.run(till.collect, { customer, method: shop.methods.Cash, amount: 1120 });
  assert.equal((await owedOnAccount(shop.store, customer)).owed.toNumber(), 0);
});

test('A deposit is money received now, never credit, and always for a layaway or a booking', async () => {
  const shop = await shopWith();
  const customer = await shop.buyer(100);
  const { id: sale } = await shop.run(till.startLayaway, { lines: [shop.line('fan', 1)], customer, deposit: shop.pay('Cash', 200) });
  const deposit = (data) => shop.send([shop.money({ Kind: 'Deposit', Customer: customer, ...data })], [sale, customer]);
  await refuses(deposit({ MethodKind: 'OnCredit', Sale: sale }), FITS);
  await refuses(deposit({ MethodKind: 'OnCredit' }), FITS);
  await refuses(deposit({ Amount: 5 }), /booking or the sale/);
  await deposit({ Amount: 5, Sale: sale });
});

test('A layaway with money on it is not cancelled before the money is given back', async () => {
  const shop = await shopWith();
  const { id: sale } = await shop.run(till.startLayaway, { lines: [shop.line('fan', 1)], customer: await shop.buyer(), deposit: shop.pay('Cash', 200) });
  await refuses(shop.send([step(sale, 'Cancel', { EndReason: 'By hand' })]), /200(\.00)? was paid on this/);
  await shop.run(till.cancelLayaway, { sale, reason: 'Changed their mind', approvedBy: shop.staff.Supervisor, refunds: [shop.pay('Cash', 200)] });
  assert.equal((await shop.entry(sale)).state, 'Cancelled');
});

test('A sale counts as returned only when all of it came back', async () => {
  const shop = await shopWith();
  const { id: sale } = await shop.sell([shop.line('fan', 2)]);
  await refuses(shop.send([step(sale, 'MarkReturned')]), /not all of this sale was brought back/i);
  const [line] = await shop.rows('saleLine', { Sale: sale });
  const back = () => shop.run(till.returnGoods, { sale, lines: [{ line: line.id, qty: 1 }], reason: 'Broken', approvedBy: shop.staff.Supervisor, refunds: [shop.pay('Cash', 1120)] });
  await back();
  await refuses(shop.send([step(sale, 'MarkReturned')]), /not all of this sale was brought back/i);
  await back();
  assert.equal((await shop.entry(sale)).state, 'Returned');
});

test('The money of a finished sale is voided only together with the sale', async () => {
  const shop = await shopWith();
  const { id: sale } = await shop.sell([shop.line('fan', 1)]);
  const [paid] = await shop.rows('payment', { Sale: sale });
  shop.as('supervisor');
  await refuses(shop.send([step(paid.id, 'Void', { VoidReason: 'By hand', Key: paid.id })], [sale]), /Void the whole sale/);
  await shop.run(till.voidSale, { sale, reason: 'Wrong item' });
  assert.equal((await shop.entry(paid.id)).state, 'Voided');
});

test('Money collected on an account by mistake is still voided alone', async () => {
  const shop = await shopWith();
  const customer = await shop.buyer(5000);
  const { id: sale } = await shop.sell([shop.line('fan', 1)], { customer, payments: [shop.pay('OnCredit')] });
  const { id: paid } = await shop.run(till.collect, { customer, method: shop.methods.Cash, amount: 100 });
  shop.as('supervisor');
  await shop.send([step(paid, 'Void', { VoidReason: 'Counted twice', Key: paid })], [sale]);
  assert.equal((await owedOnAccount(shop.store, customer)).owed.toNumber(), 1120);
});

test('Cash given back that the drawer does not hold is saved with a warning', async () => {
  const shop = await shopWith({ openingCash: 100 });
  const card = shop.pay('Card', undefined, { reference: 'A1' });
  const { id: sale } = await shop.sell([shop.line('fan', 2)], { payments: [card] });
  const [line] = await shop.rows('saleLine', { Sale: sale });
  const back = (refund) => shop.run(till.returnGoods, { sale, lines: [{ line: line.id, qty: 1 }], reason: 'Broken', approvedBy: shop.staff.Supervisor, refunds: [refund] });
  assert.deepEqual((await back(shop.pay('Card', 1120, { reference: 'A2' }))).warnings, []);
  assert.match((await back(shop.pay('Cash', 1120))).warnings.join(), /PHP 1,020\.00 more cash went out of this drawer/);

  const { id: layaway } = await shop.run(till.startLayaway, { lines: [shop.line('fan', 1)], customer: await shop.buyer(), deposit: shop.pay('Card', 50, { reference: 'A3' }) });
  const gone = await shop.run(till.cancelLayaway, { sale: layaway, reason: 'Changed their mind', approvedBy: shop.staff.Supervisor, refunds: [shop.pay('Cash', 50)] });
  assert.match(gone.warnings.join(), /PHP 1,070\.00 more cash went out/);
});

test('A cashier writes no day into the books', async () => {
  const shop = await shopWith();
  shop.store.user = PEOPLE.cashier;
  const day = (Origin) => ({ op: 'create', contentType: 'journal', id: id(), data: {
    Key: `${Origin}:${shop.day}:1`, SourceId: `${Origin}:${shop.day}`, Origin, BusinessDate: shop.day, Period: shop.day.slice(0, 7), Description: 'By hand',
    Lines: [{ Account: '1010', Debit: 100, Credit: 0 }, { Account: '4110', Debit: 0, Credit: 100 }],
  } });
  for (const origin of ['Till', 'Stock', 'Manual']) await assert.rejects(shop.store.batch([day(origin)], { key: id() }), { status: 403 });
});

test('A deposit of a stay that was used on the bill is not voided', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ nights: 1 });
  const { payment: deposit } = await hotel.do('takeDeposit', { booking, method: hotel.ids.Cash, amount: 500 });
  const voided = (payment) => hotel.store.batch(inTurn({ id }, { bills: [booking], shifts: [hotel.ctx.shift] }, [step(payment, 'Void', { VoidReason: 'By hand', Key: payment })]), { key: id() });
  const { payment: used } = await hotel.do('takePayment', { booking, method: hotel.ids.FromDeposit, amount: 300 });
  await refuses(voided(deposit), /already used or returned/);
  await voided(used);
  await voided(deposit);
  assert.equal((await hotel.store.get(deposit)).state, 'Voided');
});

test('A sale made by hand under another key is not finished, so its goods never leave unpaid', async () => {
  const shop = await shopWith({ goods: { ride: { price: 100, service: true } } });
  const { id: real } = await shop.sell([shop.line('ride', 1)]);
  const [paid] = await shop.rows('saleLine', { Sale: real });
  const { Number: number, Key: key, ...head } = (await shop.entry(real));
  const wanted = ['Kind', 'Shift', 'Cashier', 'Location', 'BusinessDate', 'OpenedAt'];
  const facts = Object.fromEntries(wanted.map((name) => [name, head[name]]));
  const made = id();
  const lineFacts = Object.fromEntries(['LineNo', 'Item', 'Description', 'Unit', 'Factor', 'BusinessDate', 'VatClass', 'TaxSetting', 'Qty', 'ListPrice', 'UnitPrice', 'PriceIncludesVat', 'VatRate', 'DiscountKind', 'UnitCost', 'Category'].map((name) => [name, paid[name]]).filter(([, value]) => value !== undefined && value !== null));
  const finish = (Key) => shop.send([
    { op: 'create', contentType: 'sale', id: made, data: { ...facts, Key } },
    { op: 'create', contentType: 'saleLine', id: id(), data: { ...lineFacts, Sale: made } },
    step(made, 'Complete', { Total: 0, CompletedAt: shop.clock.now.toISOString(), Tenders: 0, Shift: shop.shift, Cashier: head.Cashier, BusinessDate: shop.day }),
  ]);
  await refuses(finish(made), /add up to|Total/);
  await refuses(finish(id()), /under its own id/);
});

test('Goods of a layaway that was ended by hand, without letting them go, are sold and put aside again', async () => {
  const shop = await shopWith();
  const aside = async (qty) => (await shop.run(till.startLayaway, { lines: [shop.line('fan', qty)], customer: await shop.buyer() })).id;
  const held = async () => (await shop.rows('reservation')).filter((row) => row.state === 'Held').map((row) => row.Qty);
  await shop.send([step(await aside(10), 'Cancel', { EndReason: 'By hand' })]);
  assert.deepEqual(await held(), [10]);
  await shop.sell([shop.line('fan', 1)]);
  assert.deepEqual(await held(), []);

  await shop.send([step(await aside(9), 'Cancel', { EndReason: 'By hand' })]);
  await aside(4);
  assert.deepEqual(await held(), [4]);
  await refuses(shop.sell([shop.line('fan', 6)]), /put aside/);
  await shop.sell([shop.line('fan', 5)]);
});

/** A sale of one fan written by hand, finished with these payments: more is { sale, line, done } to write something else in its steps. */
async function saleByHand(shop, payments, { sale = {}, line = {}, done = {}, before = [], bills = [] } = {}) {
  const made = id();
  const [setting] = await shop.rows('taxSetting');
  const facts = { Kind: 'Sale', Shift: shop.shift, Cashier: shop.staff.Cashier, Location: shop.place, BusinessDate: shop.day, OpenedAt: shop.clock.now.toISOString() };
  const steps = [
    { op: 'create', contentType: 'sale', id: made, data: { ...facts, Key: made, ...sale } }, ...before.map((make) => make(made)),
    { op: 'create', contentType: 'saleLine', id: id(), data: {
      Sale: made, LineNo: 1, Item: shop.items.ride, Description: 'ride', Qty: 1, Unit: 'piece', Factor: 1, UnitPrice: 1120, ListPrice: 1120, BusinessDate: shop.day,
      VatClass: 'Vatable', TaxSetting: setting.id, VatRate: 0.12, PriceIncludesVat: true, DiscountKind: 'None', ...line,
    } },
    ...payments.map((data) => shop.money({ Sale: made, ...data })),
    step(made, 'Complete', { Total: 1120, CompletedAt: shop.clock.now.toISOString(), Tenders: payments.length, Shift: shop.shift, Cashier: shop.staff.Cashier, BusinessDate: shop.day, ...done }),
  ];
  await shop.send(steps, bills);
  return made;
}
const RIDE = { goods: { ride: { price: 1120, service: true } } };

test('A payment is for a bill or for a sale, never for both', async () => {
  const shop = await shopWith({ ...RIDE, packageName: 'full' });
  const customer = await shop.buyer();
  const booking = id();
  shop.store.user = PEOPLE.owner;
  await shop.store.batch(inTurn({ id }, { bills: [booking] }, [{ op: 'create', contentType: 'booking', id: booking, data: { Key: booking, Customer: customer, GuestName: 'Lea', Arrival: shop.day, Departure: '2026-07-07', Adults: 1 } }]), { key: id() });
  const { id: sold } = await shop.sell([shop.line('ride', 1)]);
  await refuses(saleByHand(shop, [{ Booking: booking, Customer: customer }], { bills: [booking] }), /for one thing/);
  for (const Kind of ['Payment', 'Deposit', 'DepositUse', 'DepositReturn', 'Refund', 'OnAccount']) {
    const MethodKind = { DepositUse: 'FromDeposit', OnAccount: 'OnCredit' }[Kind] ?? 'Cash';
    await assert.rejects(shop.send([shop.money({ Kind, MethodKind, Booking: booking, Sale: sold, Customer: customer, Amount: 1 })], [booking, sold, customer]), { status: 422 }, Kind);
  }
  await shop.send([shop.money({ Kind: 'Deposit', Booking: booking, Customer: customer, Amount: 100 })], [booking]);
  await saleByHand(shop, [{}]);
});

test('A deposit counts once for the goods it was paid for, and is not used on top of that', async () => {
  const shop = await shopWith(RIDE);
  const deposit = { Kind: 'Deposit', Amount: 560 };
  const use = (Amount) => ({ Kind: 'DepositUse', MethodKind: 'FromDeposit', Method: undefined, Amount });
  await refuses(saleByHand(shop, [deposit, use(560)]), /already count/);
  await refuses(saleByHand(shop, [{ ...deposit, Amount: 100 }, ...Array(10).fill(use(100)), use(20)]), /already count/);
  await refuses(saleByHand(shop, [deposit]), /560 is paid for 1120/);
  await saleByHand(shop, [deposit, { Amount: 560 }]);
});

test('A sale is in the name of the cashier of the drawer, or of the one who is signed in', async () => {
  const shop = await shopWith(RIDE);
  const other = shop.staff.Owner;
  assert.ok(other && other !== shop.staff.Cashier);
  await refuses(saleByHand(shop, [{}], { sale: { Cashier: other }, done: { Cashier: other } }), /in the name of the cashier/);
  await refuses(saleByHand(shop, [{}], { done: { Cashier: other } }), /in the name of the cashier/);
  await saleByHand(shop, [{}]);
  shop.as('supervisor');
  await saleByHand(shop, [{}], { done: { Cashier: shop.staff.Supervisor } });
});

test('An item that is no longer sold is not sold by hand either, nor promised, but a ticket that was held before can be finished', async () => {
  const shop = await shopWith(RIDE);
  const held = await shop.run(till.parkTicket, { lines: [shop.line('ride', 1)], label: 'Red shirt' });
  shop.store.user = PEOPLE.owner;
  await shop.store.update(shop.items.ride, { ...(await shop.store.get(shop.items.ride)).data, Inactive: true });
  const Promised = [{ Item: shop.items.ride, Unit: 'piece', Price: 1120, As: `${shop.items.ride}|piece|1120` }];
  await refuses(saleByHand(shop, [{}]), /no longer sold/);
  await refuses(saleByHand(shop, [{}], { sale: { Promised } }), /no longer sold/);
  await shop.run(till.sell, { ticket: held.id, payments: shop.cash() });
  assert.equal((await shop.entry(held.id)).state, 'Completed');
});

test('Basic goods are counted in the week of the sale, and a return takes back no more than was counted', async () => {
  const shop = await shopWith({ goods: { ride: { price: 1120, service: true, basic: true } } });
  const covered = { DiscountKind: 'Senior', DiscountIds: 'S-1', DiscountNames: 'Lola', BasicCovered: 1120, AmountOff: 56 };
  const sale = (Week, more = {}) => saleByHand(shop, [{ Amount: 1064 }], { line: covered, done: { Total: 1064 }, before: [(Sale) => ({ op: 'create', contentType: 'basicGoodsUse', id: id(), data: { Sale, IdNumber: 'S-1', Week, Amount: 1120, Day: Week, ...more } })] });
  // Monday 6 July 2026 is the day of the shop.
  for (const week of ['1999-01-01', '2026-06-29', '2026-07-07', '2026-07-13', '2026-13-06']) await refuses(sale(week), week === '2026-13-06' ? /date written/ : /week of the sale/);
  await refuses(sale('1999-01-01', { WeekFits: true }), /computed by the server/);
  await sale('2026-07-06');
  const paid = await shop.sell([shop.line('ride', 1)], { discount: { kind: 'Senior', id: 'S-1', name: 'Lola' } });
  const [line] = await shop.rows('saleLine', { Sale: paid.id });
  assert.equal(line.BasicCovered, 1120);
  await shop.run(till.returnGoods, { sale: paid.id, lines: 'all', reason: 'Not needed', approvedBy: shop.staff.Supervisor, refunds: shop.cash() });
  const uses = await shop.rows('basicGoodsUse', { IdNumber: 'S-1' });
  assert.deepEqual(uses.map((row) => row.Amount).sort((a, b) => a - b), [-1120, 1120, 1120]);
});

test('On every day of a week the Monday before it is the week of the basic goods', async () => {
  const shop = await shopWith({ goods: { ride: { price: 100, service: true, basic: true } } });
  const weeks = [];
  for (const day of ['2026-07-07', '2026-07-11', '2026-07-12', '2026-07-13', '2026-12-31', '2027-01-03', '2027-01-04', '2028-02-29', '2028-03-01']) {
    await shop.run(till.closeShift, { counted: { cash: 0 }, note: 'Test' });
    shop.goTo(day);
    await shop.open(0);
    const { id: sale } = await shop.sell([shop.line('ride', 1)], { discount: { kind: 'Senior', id: `S-${day}`, name: 'Lola' } });
    const [use] = await shop.rows('basicGoodsUse', { Sale: sale });
    weeks.push([use.Week, use.WeekFits]);
  }
  assert.deepEqual(weeks, ['2026-07-06', '2026-07-06', '2026-07-06', '2026-07-13', '2026-12-28', '2026-12-28', '2027-01-04', '2028-02-28', '2028-02-28'].map((week) => [week, true]));
});

test('Without a credit limit each sale on account needs the owner or a supervisor, with one the cashier goes up to it', async () => {
  const shop = await shopWith(RIDE);
  const stranger = await shop.buyer();
  const known = await shop.buyer(1500);
  const credit = { Kind: 'OnAccount', MethodKind: 'OnCredit' };
  await refuses(saleByHand(shop, [{ ...credit, Customer: stranger }], { sale: { Customer: stranger }, done: { CreditSeq: 1 }, bills: [stranger] }), /no credit limit yet.*needs the approval/);
  const buy = (customer, more = {}) => shop.sell([shop.line('ride', 1)], { customer, payments: [shop.pay('OnCredit')], ...more });
  await refuses(buy(stranger), /no credit limit yet.*PHP 1,120\.00 on account.*owner or a supervisor/);
  for (let time = 0; time < 2; time++) {
    const { id: sale } = await buy(stranger, { approvedBy: shop.staff.Supervisor });
    assert.equal((await shop.entry(sale)).ApprovedBy, shop.staff.Supervisor);
  }
  await buy(known);
  await refuses(buy(known), /over the credit limit/);
  assert.equal((await owedOnAccount(shop.store, stranger)).owed.toNumber(), 2240);
});

test('A shift is for today or, after midnight, for the day before, and nobody has two of one day open', async () => {
  const shop = await shopWith({ openingCash: null });
  const open = (drawer, BusinessDate) => {
    const made = id();
    shop.store.user = shop.user;
    return shop.store.batch([{ op: 'create', contentType: 'shift', id: made, data: { Key: made, Cashier: shop.staff.Cashier, Drawer: drawer, BusinessDate, OpenedAt: shop.clock.now.toISOString(), OpeningCash: 0 } }], { key: id() }).then(() => made);
  };
  const second = () => shop.run(till.openShift, { drawer: 'Side', openingCash: 0, businessDate: shop.day });
  await refuses(open('Store', '2026-07-07'), /opened for today/);
  await refuses(open('Store', '2026-07-04'), /opened for today/);
  shop.goTo('2026-07-06', 22);
  const night = await open('Store', '2026-07-06');
  await assert.rejects(open('Side', '2026-07-06'), /OneOpenShiftPerPersonAndDay/);
  await refuses(open('Side', '2026-07-07'), /opened for today/);
  await refuses(second(), /You already have an open shift at drawer Store/);

  shop.goTo('2026-07-07', 1);
  await refuses(second(), /You already have an open shift at drawer Store/);
  shop.day = '2026-07-06';
  shop.shift = night;
  await shop.sell([shop.line('fan', 1)]);
  await shop.run(till.closeShift, { counted: { cash: 1120 } });
  shop.day = '2026-07-07';
  await second();
});

test('A note in the activity log carries the name of who wrote it', async () => {
  const shop = await shopWith();
  const note = (data) => shop.send([{ op: 'create', contentType: 'auditNote', id: id(), data: { At: shop.clock.now.toISOString(), Action: 'Price changed', ...data } }]);
  await refuses(note({}), /in your own name/);
  await refuses(note({ Staff: shop.staff.Supervisor }), /in your own name/);
  await note({ Staff: shop.staff.Cashier });
});

test('One movement of stock is not told by a sale line and by another line as well', async () => {
  const shop = await shopWith();
  shop.as('supervisor');
  const level = levelId(shop.items.fan, shop.place);
  const [setting] = await shop.rows('taxSetting');
  const at = { Item: shop.items.fan, Location: shop.place, Level: level, StockQty: -1, BusinessDate: shop.day };
  const sell = (told) => {
    const [sale, sold, lost] = [id(), id(), id()];
    const line = { op: 'create', contentType: 'saleLine', id: sold, data: {
      ...at, Sale: sale, LineNo: 1, Description: 'fan', Qty: 1, Unit: 'piece', Factor: 1, UnitPrice: 1120, ListPrice: 1120, VatClass: 'Vatable', TaxSetting: setting.id, VatRate: 0.12, PriceIncludesVat: true, DiscountKind: 'None',
    } };
    const move = { op: 'create', contentType: 'stockMove', id: lost, data: { ...at, Kind: 'Adjust', Reason: 'Lost', At: shop.clock.now.toISOString(), Period: shop.day.slice(0, 7) } };
    return shop.send([
      { op: 'create', contentType: 'sale', id: sale, data: { Kind: 'Sale', Key: sale, Shift: shop.shift, Cashier: shop.staff.Cashier, Location: shop.place, BusinessDate: shop.day, OpenedAt: shop.clock.now.toISOString() } },
      step(level, 'Issue', { MoveQty: 1 }), ...told({ line, move }), step(level, 'Settle', { Line: sold }),
    ]);
  };
  await refuses(sell(({ line, move }) => [move, line]), /told by one line/);
  await refuses(sell(({ line, move }) => [line, move]), /told by one line/);
  await sell(({ line }) => [line]);
});

test('A line sold at the list price is checked without going through every line the shop ever sold', () => {
  // The server has no index on what an entry holds, so each look by field takes longer with every sale of the past.
  const { rules } = packageDocument('shop').contentTypes.saleLine;
  const looks = (more) => {
    const seen = [];
    const entries = { get: () => null, initialState: () => null, ofType: (type) => { seen.push(type); return []; } };
    const data = { Sale: id(), Item: id(), Qty: 1, UnitPrice: 25, ListPrice: 25, ...more };
    // One at a time, because the first that refuses ends them all.
    for (const rule of rules) evaluateRules([rule], 'Save', { type: 'saleLine', data: { ...data }, entries, now: new Date(), userId: 'u-joy' });
    return seen.filter((type) => type === 'saleLine').length;
  };
  assert.equal(looks({ BasicCovered: 25, DiscountKind: 'Senior', Approval: id() }), 2);
  assert.equal(looks({}), 0);
});
