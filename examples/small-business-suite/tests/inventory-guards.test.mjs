// What the server must refuse when somebody sends stock entries without the screens. Each test sends the steps as they would go over the wire.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { LocalStore, MemoryPersistence } from '../web/engine/local-store.mjs';
import { DAY, PEOPLE, openShop, packageDocument, refuses, selfTransitions } from './pos-helper.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as reports from '../web/parts/inventory/reports.mjs';
import { inBooksTurn } from '../web/parts/shared/turns.mjs';
import { submit } from '../web/demo/shop.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { create, levelId, listAll, transition } from '../web/parts/inventory/commands/common.mjs';
import { readAdjustments } from '../web/parts/inventory/screens/data.mjs';

const GOODS = { soap: { price: 150, cost: 100, opening: 100 }, rice: { price: 60, cost: 50, opening: 100, exempt: true }, can: { price: 20, cost: 10, opening: 48, units: [{ name: 'case', factor: 24, price: 450 }] } };

async function openRaw(options = {}) {
  const shop = await openShop({ goods: GOODS, ...options });
  const add = async (type, data) => shop.add(type, data);
  const [bodega, third] = [await add('location', { Name: 'Bodega', Kind: 'Warehouse' }), await add('location', { Name: 'Third', Kind: 'Warehouse' })];
  shop.supplier = await add('supplier', { Name: 'Raw goods', TermsDays: 0 });
  const level = (key, place = shop.place) => levelId(shop.items[key], place);
  const move = (kind, key, qty, more = {}, place = shop.place) => create('stockMove', randomUUID(), {
    Kind: kind, Item: shop.items[key], Location: place, Level: level(key, place), StockQty: qty, BusinessDate: shop.day, At: shop.clock.now.toISOString(), Period: shop.day.slice(0, 7), ...more,
  });
  const moves = (line, data = {}, name = line.data.StockQty < 0 ? 'Issue' : 'Receive') => [
    transition(line.data.Level, name, { MoveQty: Math.abs(line.data.StockQty), ...(name === 'Receive' && { GivenValue: 100 * line.data.StockQty }), ...data }), line, transition(line.data.Level, 'Settle', { Line: line.id }),
  ];
  const head = (more = {}) => create('receipt', randomUUID(), { Kind: 'Receipt', Supplier: shop.supplier, Location: shop.place, BusinessDate: shop.day, DueDate: shop.day, Period: shop.day.slice(0, 7), ...more });
  const came = (receipt, key, qty, cost, more = {}) => create('receiptLine', randomUUID(), {
    Receipt: receipt.id, Supplier: receipt.data.Supplier, Item: shop.items[key], Location: shop.place, BusinessDate: receipt.data.BusinessDate, Unit: 'piece', Factor: 1, Qty: qty, UnitCost: cost, PriceIncludesVat: true, VatRate: 0, ...more,
  });
  const send = (who, steps) => { shop.as(who); shop.store.user = shop.user; return shop.store.batch(steps.flat()); };
  return Object.assign(shop, { bodega, third, level, move, moves, head, came, send });
}

const clerkTakes = (shop, kind, more) => shop.send('clerk', shop.moves(shop.move(kind, 'soap', -40, more)));
const unmoved = async (shop, key = 'soap') => assert.equal((await shop.onHand(key)).qty, GOODS[key].opening);

test('goods do not leave the stock under a kind that only brings goods in', async () => {
  const shop = await openRaw();
  for (const kind of ['Opening', 'SaleVoid', 'IssueBack', 'TransferIn', 'ConvertIn']) await refuses(clerkTakes(shop, kind), /only come in|adjustment/);
  await unmoved(shop);
});

test('goods do not leave as moved or packed when nothing says where they went', async () => {
  const shop = await openRaw();
  for (const kind of ['TransferOut', 'ConvertOut']) await refuses(clerkTakes(shop, kind), /adjustment/);
  await refuses(clerkTakes(shop, 'TransferOut', { SourceId: randomUUID() }), /adjustment/);
  await refuses(clerkTakes(shop, 'Issue', { SourceId: randomUUID() }), /project/);
  await clerkTakes(shop, 'Issue');
  await clerkTakes(shop, 'Adjust', { Reason: 'Lost' });
  assert.equal((await shop.onHand('soap')).qty, 20);
});

const transferSteps = (shop, qty = 10) => {
  const head = create('stockTransfer', randomUUID(), { From: shop.place, To: shop.bodega, BusinessDate: shop.day });
  const [out, into] = [shop.move('TransferOut', 'soap', -qty, { SourceId: head.id }), shop.move('TransferIn', 'soap', qty, { SourceId: head.id }, shop.bodega)];
  const makes = [shop.bodega, shop.third].map((place) => create('stockLevel', shop.level('soap', place), { Item: shop.items.soap, Location: place }));
  const arrive = (line) => [transition(line.data.Level, 'Arrive', { MoveQty: qty, FromLevel: out.data.Level }), line];
  return { head, out, into, makes, arrive, leave: [head, transition(out.data.Level, 'Issue', { MoveQty: qty }), out], settle: (line) => transition(line.data.Level, 'Settle', { Line: line.id }) };
};

test('goods that leave for another place arrive there, and only once', async () => {
  const shop = await openRaw();
  const lone = transferSteps(shop);
  await refuses(shop.send('clerk', [...lone.makes, ...lone.leave, lone.settle(lone.out)]), /not arrived/);
  const twice = transferSteps(shop);
  const again = shop.move('TransferIn', 'soap', 10, { SourceId: twice.head.id }, shop.third);
  await refuses(shop.send('clerk', [...twice.makes, ...twice.leave, ...twice.arrive(twice.into), ...twice.arrive(again), ...[twice.out, twice.into, again].map(twice.settle)]), /place/);
  const back = shop.move('TransferIn', 'soap', 10, { SourceId: twice.head.id }, shop.bodega);
  await refuses(shop.send('clerk', [...twice.makes, ...twice.leave, ...twice.arrive(twice.into), twice.settle(twice.into), ...twice.arrive(back), ...[twice.out, back].map(twice.settle)]), /what just left/);
  await unmoved(shop);
  const fine = transferSteps(shop);
  await shop.send('clerk', [...fine.makes, ...fine.leave, ...fine.arrive(fine.into), ...[fine.out, fine.into].map(fine.settle)]);
  assert.deepEqual([(await shop.onHand('soap')).qty, (await shop.onHand('soap', shop.bodega)).qty], [90, 10]);
});

test('a level somebody left half moved can still be settled by others, so the till is never stopped', async () => {
  const shop = await openRaw();
  const lone = transferSteps(shop);
  await shop.send('clerk', lone.leave);
  await shop.as('cashier').sell([shop.line('soap', 1)]);
  assert.equal((await shop.onHand('soap')).qty, 89);
  shop.store.user = shop.as('owner').user;
  const shown = await reports.adjustments(shop.store, { from: DAY, to: DAY });
  assert.deepEqual(shown.rows.filter((row) => row.alone).map((row) => [row.kind, row.qty]), [['TransferOut', -10]]);
});

test('the same item twice in one transfer still goes over', async () => {
  const shop = await openRaw();
  await shop.as('clerk').run(stock.transferStock, { from: shop.place, to: shop.bodega, lines: [shop.line('soap', 3), shop.line('soap', 4)] });
  assert.equal((await shop.onHand('soap', shop.bodega)).qty, 7);
});

test('a voided sale brings back what it sold, once, and only when it is voided', async () => {
  const shop = await openRaw();
  const { id: sale } = await shop.sell([shop.line('soap', 5)]);
  const back = (qty, value) => shop.moves(shop.move('SaleVoid', 'soap', qty, { SourceId: sale }), { GivenValue: value });
  await refuses(shop.send('clerk', back(5, 500)), /voided sale/);
  await shop.as('supervisor').run(till.voidSale, { sale, reason: 'Wrong ticket' });
  await unmoved(shop);
  await refuses(shop.send('clerk', back(5, 500)), /voided sale/);
});

test('opening stock is only the first entry of an item in a place', async () => {
  const shop = await openRaw();
  await refuses(shop.send('clerk', shop.moves(shop.move('Opening', 'soap', 10))), /first/);
});

test('the difference of a count is posted by the owner or a supervisor, once and as it was counted', async () => {
  const shop = await openRaw();
  const { id: count } = await shop.as('clerk').run(stock.recordCount, { lines: [shop.items.soap].map((item) => ({ item, counted: 60 })) });
  const post = (who, qty, more) => shop.send(who, shop.moves(shop.move('Count', 'soap', qty, { SourceId: count, ...more })));
  await refuses(post('clerk', -40), /owner or a supervisor/);
  await refuses(post('supervisor', -50), /count/);
  await refuses(post('supervisor', -40, { SourceId: randomUUID() }), /count/);
  await post('supervisor', -40);
  await refuses(post('supervisor', -40), /count/);
  await shop.as('supervisor').run(stock.postCount, { count });
  assert.equal((await shop.onHand('soap')).qty, 60);
});

test('no more is put back than was taken, for no more than it took out', async () => {
  const shop = await openRaw();
  const taken = shop.move('Issue', 'soap', -10);
  await shop.send('clerk', shop.moves(taken));
  const back = (qty, value, more) => shop.send('clerk', shop.moves(shop.move('IssueBack', 'soap', qty, { SourceId: taken.id, ...more }), { GivenValue: value }));
  await refuses(back(30, 3000), /put back/);
  await refuses(back(4, 4000), /put back/);
  await refuses(back(4, 1), /put back/);
  await refuses(back(4, 400, { SourceId: undefined }), /put back/);
  await back(4, 400);
  await refuses(back(7, 700), /put back/);
  await back(6, 600);
  await unmoved(shop);
});

test('goods worth one peso, taken for use and put back one by one, are worth one peso again', async () => {
  const shop = await openRaw({ goods: { clip: { price: 1, cost: 0.1429, opening: 7 } } });
  const before = await shop.onHand('clip');
  assert.equal(before.value, 1);
  await shop.as('clerk').run(stock.issueStock, { lines: [shop.line('clip', 7)] });
  const [taken] = await shop.rows('stockMove', { Kind: 'Issue' });
  for (let i = 0; i < 7; i++) await shop.run(stock.returnIssued, { move: taken.id, qty: 1 });
  assert.deepEqual(await shop.onHand('clip'), before);
});

test('an older page that rounds each piece by itself can still put goods back', async () => {
  const shop = await openRaw({ goods: { clip: { price: 1, cost: 0.1429, opening: 7 } } });
  const taken = shop.move('Issue', 'clip', -7);
  await shop.send('clerk', shop.moves(taken));
  for (let i = 0; i < 7; i++) await shop.send('clerk', shop.moves(shop.move('IssueBack', 'clip', 1, { SourceId: taken.id, Period: undefined }), { GivenValue: 0.14 }));
  assert.equal((await shop.onHand('clip')).qty, 7);
});

test('found goods above twice their average cost need an approval', async () => {
  const shop = await openRaw();
  const found = (value, more) => shop.moves(shop.move('Adjust', 'soap', 0.01, { Reason: 'Found', ...more }), { GivenValue: value });
  await refuses(shop.send('clerk', found(500000)), /approval/);
  await shop.send('clerk', found(2));
  const lines = [shop.line('soap', 1, { unitCost: 900 })];
  await refuses(shop.as('clerk').run(stock.adjustStock, { reason: 'Found', note: 'Better kind', lines }), /approval/);
  await shop.as('clerk').run(stock.adjustStock, { reason: 'Found', note: 'Better kind', lines, approvedBy: shop.staff.Owner });
  const [entry] = await shop.rows('approval', { Action: 'StockValue' });
  await refuses(shop.send('clerk', shop.moves(shop.move('Adjust', 'soap', 1, { Reason: 'Found', Approval: entry.id }), { GivenValue: 900 })), /approval|already/i);
  await shop.as('owner').run(stock.adjustStock, { reason: 'Found', note: 'Better kind', lines });
  assert.equal((await shop.onHand('soap')).qty, 102.01);
});

test('one movement is not told by two lines of different kinds', async () => {
  const shop = await openRaw();
  await shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('soap', 10, { unitCost: 100 })] });
  const [line] = await shop.rows('receiptLine');
  const head = shop.head({ Kind: 'Return' });
  const back = shop.came(head, 'soap', -10, 100, { ReturnOf: line.id, Level: shop.level('soap'), StockQty: -10, VatRate: line.VatRate });
  const lost = shop.move('Adjust', 'soap', -10, { Reason: 'Damaged' });
  const level = shop.level('soap');
  for (const lines of [[back, lost], [lost, back]]) {
    await refuses(shop.send('clerk', [transition(level, 'Issue', { MoveQty: 10 }), head, ...lines, transition(level, 'Settle', { Line: lost.id })]), /one line/);
  }
});

test('a delivery takes tracked goods into the stock, in the size of their unit', async () => {
  const shop = await openRaw();
  const head = shop.head();
  await refuses(shop.send('clerk', [head, shop.came(head, 'soap', 10, 100)]), /kept in stock/);
  const line = (more, qty) => shop.came(head, 'can', 1, 240, { Unit: 'case', Level: shop.level('can'), StockQty: qty, ...more });
  const take = (one, qty) => [head, transition(shop.level('can'), 'Receive', { MoveQty: qty, GivenValue: 240 }), one, transition(shop.level('can'), 'Settle', { Line: one.id })];
  await refuses(shop.send('clerk', take(line({ Factor: 20 }, 20), 20)), /this size/);
  await refuses(shop.send('clerk', take(line({ Factor: 24 }, 20), 20)), /kept in stock/);
  await shop.send('clerk', take(line({ Factor: 24 }, 24), 24));
  assert.equal((await shop.onHand('can')).qty, 72);
});

test('goods that came into the stock leave it when they go back to the supplier', async () => {
  const shop = await openRaw();
  await shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('soap', 10, { unitCost: 100 })] });
  const [line] = await shop.rows('receiptLine');
  const head = shop.head({ Kind: 'Return' });
  await refuses(shop.send('clerk', [head, shop.came(head, 'soap', -10, 100, { ReturnOf: line.id, VatRate: line.VatRate })]), /stock/);
});

test('exempt goods bring no VAT to claim', async () => {
  const shop = await openRaw();
  const [tax] = await shop.rows('taxSetting');
  const supplier = await shop.add('supplier', { Name: 'With VAT', ChargesVat: true, TermsDays: 0 });
  const head = shop.head({ Supplier: supplier });
  const line = (key) => shop.came(head, key, 1, 112, { VatRate: 0.12, TaxSetting: tax.id, Level: shop.level(key), StockQty: 1 });
  const take = (one) => [head, transition(one.data.Level, 'Receive', { MoveQty: 1, GivenValue: 100 }), one, transition(one.data.Level, 'Settle', { Line: one.id })];
  await refuses(shop.send('clerk', take(line('rice'))), /exempt/);
  await shop.send('clerk', take(line('soap')));
});

const DATES = [['2026-13-45', /date/], ['2026-02-31', /date/], ['20260706', /date/], ['2031-02-10', /clock/], ['2026-07-07', /clock/], ['2026-06-10', /closed/]];

test('every stock entry has a real date, not after today and not in a closed month', async () => {
  const shop = await openRaw();
  shop.as('owner');
  shop.store.user = shop.user;
  await shop.store.batch(inBooksTurn({ id: randomUUID }, [create('periodClose', randomUUID(), { Period: '2026-06' })]));
  const lost = (date, more) => shop.moves(shop.move('Adjust', 'soap', -1, { Reason: 'Lost', BusinessDate: date, Period: date.slice(0, 7), ...more }));
  const delivery = (date, more) => { const head = shop.head({ BusinessDate: date, Period: date.slice(0, 7), ...more }); const line = shop.came(head, 'soap', 1, 100, { Level: shop.level('soap'), StockQty: 1 }); return [head, ...shop.moves(line)]; };
  const paid = (date, more) => [create('supplierPayment', randomUUID(), { Supplier: shop.supplier, Method: shop.methods.Bank ?? shop.methods.Cash, MethodKind: shop.methods.Bank ? 'BankTransfer' : 'Cash', Amount: 1, Seq: 50, BusinessDate: date, PaidAt: shop.clock.now.toISOString(), Period: date.slice(0, 7), ...more })];
  for (const [date, words] of DATES) {
    for (const [who, steps] of [['clerk', lost], ['clerk', delivery], ['bookkeeper', paid]]) {
      await refuses(shop.send(who, steps(date)), words);
      await refuses(shop.send(who, steps(date, { Period: undefined })), words);
    }
    if (words.source === 'closed') continue;
    await refuses(shop.send('clerk', [create('stockTransfer', randomUUID(), { From: shop.place, To: shop.bodega, BusinessDate: date })]), words);
    await refuses(shop.send('clerk', [create('stockCount', randomUUID(), { Location: shop.place, BusinessDate: date, Lines: [] })]), words);
    await refuses(shop.send('clerk', [create('purchaseOrder', randomUUID(), { Supplier: shop.supplier, Location: shop.place, OrderDate: date })]), words);
  }
  await refuses(shop.send('clerk', lost('2026-06-10', { Period: '2026-07' })), /does not hold the date/);
  await unmoved(shop);
});

test('an entry made yesterday and sent today is taken, also from a page that does not say the month', async () => {
  const shop = await openRaw();
  await shop.send('clerk', shop.moves(shop.move('Adjust', 'soap', -1, { Reason: 'Lost', BusinessDate: '2026-07-05' })));
  await shop.send('clerk', shop.moves(shop.move('Adjust', 'soap', -1, { Reason: 'Lost', BusinessDate: '2026-07-05', Period: undefined })));
  assert.equal((await shop.onHand('soap')).qty, 98);
});

test('a device that knows its clock is wrong says so before anything is saved', async () => {
  const shop = await openRaw();
  shop.as('clerk');
  shop.store.clockAhead = 365 * 86400000;
  const lines = [shop.line('soap', -1)];
  await refuses(shop.run(stock.adjustStock, { reason: 'Lost', lines }), /clock of this device/);
  await refuses(shop.run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('soap', 1)] }), /clock of this device/);
  shop.store.clockAhead = 4 * 60000;
  await shop.run(stock.adjustStock, { reason: 'Lost', lines });
});

test('nobody writes that somebody else approved an order, and only an approved order is received', async () => {
  const shop = await openRaw();
  const order = (more) => create('purchaseOrder', randomUUID(), { Supplier: shop.supplier, Location: shop.place, OrderDate: DAY, ...more });
  const lineOf = (head, more = {}) => create('purchaseLine', randomUUID(), { Order: head.id, Item: shop.items.can, Unit: 'case', Factor: 24, Qty: 1, UnitCost: 240, ...more });
  await refuses(shop.send('clerk', [order({ ApprovedBy: shop.staff.Owner })]), /approve/);
  const wrongSize = order();
  await refuses(shop.send('clerk', [wrongSize, lineOf(wrongSize, { Factor: 20 })]), /this size/);
  const draft = order();
  const line = lineOf(draft);
  await shop.send('clerk', [draft, line]);
  const receive = (head, more) => { const one = shop.came(head, 'can', 1, 240, { Unit: 'case', Factor: 24, OrderLine: line.id, Level: shop.level('can'), StockQty: 24, ...more }); return [head, transition(shop.level('can'), 'Receive', { MoveQty: 24, GivenValue: 240 }), one, transition(shop.level('can'), 'Settle', { Line: one.id })]; };
  await refuses(shop.send('clerk', receive(shop.head())), /order/);
  await refuses(shop.send('supervisor', [transition(draft.id, 'Approve', { ApprovedBy: shop.staff.Owner })]), /approve/);
  await shop.send('supervisor', [transition(draft.id, 'Approve', { ApprovedBy: shop.staff.Supervisor })]);
  await refuses(shop.send('clerk', receive(shop.head())), /order/);
  await shop.send('clerk', receive(shop.head({ Order: draft.id })));
});

test('a payment names a bill of the supplier who is paid, and the kind of its method', async () => {
  const shop = await openRaw();
  const { id: bill } = await shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('soap', 1, { unitCost: 100 })] });
  const other = await shop.add('supplier', { Name: 'Other', TermsDays: 0 });
  const pay = (Supplier, more) => shop.send('bookkeeper', [create('supplierPayment', randomUUID(), { Supplier, Method: shop.methods.Cash, MethodKind: 'Cash', Amount: 5, Seq: 1, BusinessDate: DAY, Period: DAY.slice(0, 7), PaidAt: shop.clock.now.toISOString(), ...more })]);
  await refuses(pay(other, { Receipt: bill }), /another supplier/);
  await refuses(pay(other, { MethodKind: 'BankTransfer' }), /method/);
  await pay(shop.supplier, { Receipt: bill });
});

test('a new stock level starts at the cost of the item, whatever the page says', async () => {
  const shop = await openRaw();
  const id = shop.level('soap', shop.third);
  await shop.send('cashier', [create('stockLevel', id, { Item: shop.items.soap, Location: shop.third, CostBefore: 999999 })]);
  assert.equal((await shop.entry(id)).AverageCost, 100);
});

test('a page that does not name the line of a movement is told that it is old', async () => {
  const shop = await openRaw();
  await refuses(shop.send('clerk', shop.moves(shop.move('Adjust', 'soap', -1, { Reason: 'Lost' })).slice(0, 2).concat(transition(shop.level('soap'), 'Settle'))), /This page is older than the server/);
});

const [HUGE, MANY] = [100_000_000_000_000, 1_000_000_000_000];

/** Every entry of the stock part that somebody writes a number on, with that number as given. */
function numbersOf(shop, { price, qty, stocked, paid, days, percent }) {
  const today = { BusinessDate: shop.day, At: shop.clock.now.toISOString() };
  const priced = { Item: shop.items.soap, Cost: 100, ...today };
  const ordered = (more, terms) => {
    const order = create('purchaseOrder', randomUUID(), { Supplier: shop.supplier, Location: shop.place, OrderDate: shop.day, TermsDays: terms });
    return [order, create('purchaseLine', randomUUID(), { Order: order.id, Item: shop.items.soap, Unit: 'piece', Factor: 1, Qty: 1, UnitCost: 100, ...more })];
  };
  const delivered = (count, cost, more) => {
    const receipt = shop.head();
    const line = shop.came(receipt, 'soap', count, cost, more);
    Object.assign(line.data, { Level: shop.level('soap'), StockQty: count });
    return [receipt, ...shop.moves(line, { GivenValue: count * cost - (more?.AmountOff ?? 0) })];
  };
  const unit = (more) => [create('itemUnit', randomUUID(), { Item: shop.items.soap, Name: randomUUID(), Factor: 1, ...more })];
  const pay = (amount) => [create('supplierPayment', randomUUID(), { Supplier: shop.supplier, Method: shop.bank, MethodKind: 'BankTransfer', Amount: amount, Seq: 1, BusinessDate: shop.day, Period: shop.day.slice(0, 7), PaidAt: today.At, Reference: 'R-1' })];
  return {
    'the cost on an order': ordered({ UnitCost: price }), 'the quantity on an order': ordered({ Qty: qty }), 'the days to pay of an order': ordered({}, days),
    'the cost on a delivery': delivered(1, price), 'the quantity on a delivery': delivered(qty, 100), 'the discount on a delivery': delivered(1_000_000, 100, { AmountOff: price }),
    'the price of a unit': unit({ Price: price }), 'the size of a unit': unit({ Factor: qty }), 'the size of a pack': [create('itemPack', randomUUID(), { Item: shop.items.can, Holds: shop.items.soap, Factor: qty })],
    ...Object.fromEntries(['itemPrice', 'priceSuggestion'].flatMap((type) => [
      [`the price on ${type}`, { ...priced, PriceTyped: price }], [`the cost on ${type}`, { ...priced, Cost: price, PriceTyped: 1 }], [`the mark-up on ${type}`, { ...priced, Cost: 1, MarkupAsked: percent }],
    ].map(([name, data]) => [name, [create(type, randomUUID(), data)]]))),
    'the days to pay of a supplier': [create('supplier', randomUUID(), { Name: randomUUID(), TermsDays: days })],
    'the amount of a payment': pay(paid),
    'the quantity of an adjustment': shop.moves(shop.move('Adjust', 'soap', stocked, { Reason: 'Found' })),
    'the quantity of a count': [create('stockCount', randomUUID(), { Location: shop.place, BusinessDate: shop.day, Lines: [{ Item: shop.items.soap, Expected: 100, Counted: stocked }] })],
  };
}

const withBank = async (shop) => { shop.bank = (await shop.rows('payMethod')).find((row) => row.Kind === 'BankTransfer').id; return shop; };

test('a price, a cost, a quantity and an amount have a highest value', async () => {
  const highest = { price: 10_000_000, qty: 1_000_000, stocked: 100_000_000, paid: 100_000_000, days: 3650, percent: 100_000 };
  const above = { price: 10_000_000.01, qty: 1_000_001, stocked: 100_000_001, paid: 100_000_000.01, days: 3651, percent: 100_001 };
  const names = Object.keys(numbersOf(await withBank(await openRaw()), highest));
  assert.equal(names.length, 19);
  for (const name of names) {
    const shop = await withBank(await openRaw());
    const rejected = await shop.send('owner', numbersOf(shop, above)[name]).then(() => 'saved', (error) => error);
    assert.notEqual(rejected, 'saved', name);
    assert.match(`${rejected.detail ?? rejected.message}`, /at most|too large/, name);
    await shop.send('owner', numbersOf(shop, highest)[name]);
  }
});

test('a price that a mark-up lifts above the highest is refused', async () => {
  const shop = await openRaw();
  const priced = (type, MarkupAsked) => [create(type, randomUUID(), { Item: shop.items.soap, Cost: 100_000, MarkupAsked, BusinessDate: shop.day, At: shop.clock.now.toISOString() })];
  for (const type of ['itemPrice', 'priceSuggestion']) {
    await refuses(shop.send('owner', priced(type, 9_900.01)), /at most/);
    await shop.send('owner', priced(type, 9_900));
  }
});

test('goods leave in a very large quantity only when that many are there', async () => {
  const shop = await openRaw({ belowZero: 'Warn' });
  await refuses(shop.send('clerk', shop.moves(shop.move('Issue', 'soap', -100_000_001))), /at most/);
  await unmoved(shop);
});

// A server that ran an older edition may hold what is refused now.

const NEW_RULES = ['not-after-today', 'month-of-date', 'month-open', 'month-open-for-an-older-page', 'only-comes-in', 'only-leaves', 'opening-comes-first', 'of-its-transfer', 'arrives-once', 'of-its-pack', 'of-its-voided-sale', 'of-its-count',
  'taken-for-a-project', 'put-back-as-taken', 'worth-what-is-usual', 'other-half-is-there', 'names-its-line', 'approved-in-the-own-name', 'approves-in-the-own-name', 'of-its-order', 'size-of-its-unit', 'goods-name-their-stock', 'leaves-the-stock-it-went-into', 'not-too-large'];

/** The same business on the package before these rules and on the one with them. */
async function olderShop() {
  const persistence = new MemoryPersistence();
  const older = structuredClone(packageDocument('shop'));
  let left = 0;
  for (const type of Object.values(older.contentTypes)) {
    const before = type.rules?.length ?? 0;
    type.rules = type.rules?.filter((rule) => !NEW_RULES.includes(rule.name));
    left += before - (type.rules?.length ?? 0);
    for (const { name, validationRules } of type.fields) if (name !== 'VatRate') delete validationRules?.max;
  }
  delete older.contentTypes.stockCount.fields.find((field) => field.name === 'Lines').jsonSchema.items.properties.Counted.maximum;
  assert.ok(left > NEW_RULES.length, `only ${left} rules were left out`);
  const shop = await openRaw({ document: older, persistence });
  const upgrade = () => {
    const { user } = shop.store;
    const store = new LocalStore(packageDocument('shop'), { persistence, user, clock: () => shop.clock.now, selfTransitions, timeZone: 'Asia/Manila' });
    // The helpers of the shop go on with the store they were made with, which still has the older package.
    Object.assign(shop, {
      store,
      run: (command, input) => { shop.clock.now = new Date(shop.clock.now.getTime() + 60000); store.user = shop.user; return submit(store, withApproval(command, shop), input, shop.ctx()); },
      rows: (type, where) => listAll(store, type, { where }),
      onHand: async (key) => { const [level] = await listAll(store, 'stockLevel', { where: { Item: shop.items[key], Location: shop.place } }); return { qty: level.Balance, value: level.Value }; },
    });
  };
  return { shop, upgrade };
}

test('old entries that name nothing are listed with the adjustments after an upgrade', async () => {
  const { shop, upgrade } = await olderShop();
  for (const kind of ['SaleVoid', 'Opening', 'TransferOut', 'ConvertOut']) await shop.send('clerk', shop.moves(shop.move(kind, 'soap', -5, { Period: undefined })));
  await shop.as('clerk').run(stock.transferStock, { from: shop.place, to: shop.bodega, lines: [shop.line('can', 3)] });
  const { id: sale } = await shop.as('cashier').sell([shop.line('can', 1)]);
  await shop.as('supervisor').run(till.voidSale, { sale, reason: 'Wrong ticket' });
  const twice = transferSteps(shop);
  const again = shop.move('TransferIn', 'soap', 10, { SourceId: twice.head.id }, shop.third);
  await shop.send('clerk', [...twice.makes, ...twice.leave, ...twice.arrive(twice.into), ...twice.arrive(again), ...[twice.out, twice.into, again].map(twice.settle)]);
  upgrade();
  shop.as('owner');
  shop.store.user = shop.user;
  const { rows, total } = await reports.adjustments(shop.store, { from: DAY, to: DAY });
  const wanted = [['ConvertOut', -5], ['Opening', -5], ['SaleVoid', -5], ['TransferIn', 10], ['TransferOut', -5]];
  assert.deepEqual(rows.map((row) => [row.kind, row.qty]).sort(), wanted);
  assert.ok(rows.every((row) => row.alone));
  assert.equal(total, -1000);
  const shown = await readAdjustments(shop.store, { from: DAY, to: DAY });
  assert.deepEqual(shown.lines.map((row) => [row.kind, row.qty]).sort(), wanted);
  assert.equal(shown.papers.length, 5);
});

test('old entries can still be sent back, paid, approved, settled and put back after an upgrade', async () => {
  const { shop, upgrade } = await olderShop();
  const bill = shop.head({ Period: undefined });
  const free = shop.came(bill, 'soap', 10, 100);
  await shop.send('clerk', [bill, free]);
  const { id: goods } = await shop.as('clerk').run(stock.receiveDelivery, { supplier: shop.supplier, lines: [shop.line('soap', 10, { unitCost: 100 })] });
  const order = create('purchaseOrder', randomUUID(), { Supplier: shop.supplier, Location: shop.place, OrderDate: DAY, ApprovedBy: shop.staff.Owner });
  await shop.send('clerk', [order, create('purchaseLine', randomUUID(), { Order: order.id, Item: shop.items.can, Unit: 'case', Factor: 20, Qty: 1, UnitCost: 240 })]);
  await shop.as('clerk').run(stock.issueStock, { lines: [shop.line('soap', 4)] });
  const lone = transferSteps(shop);
  await shop.send('clerk', lone.leave);
  upgrade();
  // What left and never arrived is not finished by the person who wrote it, and is by anybody else.
  const takesOne = () => shop.run(stock.issueStock, { lines: [shop.line('soap', 1)] });
  shop.as('clerk');
  await refuses(takesOne(), /not arrived anywhere/);
  shop.as('supervisor');
  await takesOne();
  for (const receipt of [bill.id, goods]) {
    const [line] = await shop.rows('receiptLine', { Receipt: receipt });
    await shop.as('clerk').run(stock.returnToSupplier, { receipt, reason: 'Broken', lines: [{ line: line.id, qty: 10 }] });
  }
  await shop.as('supervisor').run(stock.approveOrder, { order: order.id, approvedBy: shop.staff.Supervisor });
  const [line] = await shop.rows('purchaseLine', { Order: order.id });
  await shop.as('clerk').run(stock.receiveDelivery, { order: order.id, lines: [{ orderLine: line.id, qty: 1 }] });
  const taken = (await shop.rows('stockMove', { Kind: 'Issue' })).find((move) => move.StockQty === -4);
  await shop.run(stock.returnIssued, { move: taken.id });
  assert.equal((await shop.onHand('soap')).qty, 89);
  assert.equal((await shop.onHand('can')).qty, 68);
  assert.deepEqual((await reports.checkStock(Object.assign(shop.store, { user: PEOPLE.owner }))).rows, []);
});

test('old entries with an amount or a quantity far too large can be taken back after an upgrade', async () => {
  const { shop, upgrade } = await olderShop();
  await withBank(shop);
  const huge = numbersOf(shop, { price: HUGE, qty: MANY, stocked: MANY, paid: HUGE, days: 2_000_000_000, percent: HUGE });
  const saved = ['the cost on an order', 'the quantity on an order', 'the days to pay of an order', 'the cost on a delivery', 'the price on priceSuggestion', 'the amount of a payment', 'the quantity of an adjustment', 'the quantity of a count'];
  for (const name of saved) await shop.send(/order|Suggestion/.test(name) ? 'clerk' : 'owner', huge[name]);
  const [draft, approved, late] = saved.slice(0, 3).map((name) => huge[name][0].id);
  await shop.send('owner', [transition(late, 'Approve', { ApprovedBy: shop.staff.Owner }), transition(approved, 'Approve', { ApprovedBy: shop.staff.Owner })]);
  upgrade();

  await shop.as('owner').run(stock.cancelOrder, { order: draft, reason: 'Typing error' });
  await shop.run(stock.cancelOrder, { order: approved, reason: 'Typing error' });
  await shop.run(stock.closeOrder, { order: late, reason: 'Typing error' });
  await shop.run(stock.voidSupplierPayment, { payment: huge['the amount of a payment'][0].id, reason: 'Typing error' });
  await shop.run(stock.declinePrice, { suggestion: huge['the price on priceSuggestion'][0].id, reason: 'Typing error' });
  await shop.run(stock.cancelCount, { count: huge['the quantity of a count'][0].id, reason: 'Typing error' });
  await shop.run(stock.adjustStock, { reason: 'Correction', lines: [shop.line('soap', -MANY)] });
  const receipt = huge['the cost on a delivery'][0].id;
  const [line] = await shop.rows('receiptLine', { Receipt: receipt });
  const back = await shop.run(stock.returnToSupplier, { receipt, reason: 'Typing error', lines: [{ line: line.id, qty: 1 }] });
  assert.equal(back.total, HUGE);

  const states = await Promise.all([draft, approved, late, huge['the amount of a payment'][0].id, huge['the price on priceSuggestion'][0].id, huge['the quantity of a count'][0].id].map(async (id) => (await shop.store.get(id)).state));
  assert.deepEqual(states, ['Cancelled', 'Cancelled', 'Closed', 'Voided', 'Declined', 'Cancelled']);
  assert.equal((await shop.onHand('soap')).qty, 100);
});
