// Upgrades a server on which a shop already bought goods, and goes on with those bills. Skipped unless an empty server and the folder of an earlier
// edition are named. That edition installs itself and does the buying; this one upgrades it.
// Name edition 0.3.17 or an earlier one to see a bill without its VAT put right: a later one does not save such a bill, and saves it with its VAT inside.
//   git worktree add /tmp/earlier <commit>
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_BEFORE=/tmp/earlier/examples/small-business-suite SUITE_VAT=<yes or no> SUITE_PASSWORD=<of admin> \
//     node --test tests/inventory-upgrade-server.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID as id } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { addDays } from '../web/shell/dates.mjs';

const { SUITE_SERVER, SUITE_BEFORE, SUITE_VAT = 'yes', SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER && SUITE_BEFORE ? false : 'SUITE_SERVER or SUITE_BEFORE is not set', timeout: 300000 };
const HERE = new URL('..', import.meta.url).href;
const isRegistered = SUITE_VAT === 'yes';
const DAY = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);
const password = `${SUITE_PASSWORD}-staff`;
const plan = {
  server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: isRegistered, from: '2025-01-01', business: { Name: 'Example Shop' },
  staff: 'Name,Position,SignIn\nOlga Sy,Owner,olga\nKlaro Go,Stock clerk,klaro\n', passwords: () => ({ for: () => password }),
};

/** The program as it is in one folder, with somebody signed in to it. A phone that stays open goes on with the earlier one after the upgrade. */
async function program(folder) {
  const part = (path) => import(new URL(path, folder).href);
  const [{ ApiStore }, { submit }, stock, till, reports, { supplierBills }, { setUpBusiness }] = await Promise.all(['web/engine/api-store.mjs', 'web/demo/shop.mjs', 'web/parts/inventory/commands.mjs', 'web/parts/pos/commands.mjs', 'web/parts/inventory/reports.mjs', 'web/parts/inventory/payables.mjs', 'tools/setup-business.mjs'].map(part));
  const packageDocument = JSON.parse(readFileSync(new URL('package/dist/shop.json', folder), 'utf8'));
  const signIn = async (name) => {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
    await store.login(`${name}@staff.invalid`, password);
    const ctx = (more) => ({ now: new Date(), businessDate: DAY, user: store.user, id, ...more });
    return { store, ctx, run: (command, input, more) => submit(store, command, input, ctx(more)), rows: async (type) => (await store.list(type)).map((entry) => ({ ...entry.data, id: entry.id, state: entry.state })) };
  };
  const bills = async (store) => Object.fromEntries((await supplierBills(store)).rows.map((row) => [row.SupplierInvoice, [row.total.toNumber(), row.balance.toNumber()]]));
  return { stock, till, reports, setUpBusiness, signIn, bills, version: packageDocument.package.version };
}

const linesOf = async ({ rows }, receipt) => (await rows('receiptLine')).filter((line) => line.Receipt === receipt);
const figures = (rows) => Object.fromEntries(rows.map((row) => [row.id, [row.Qty, row.UnitCost, row.AmountOff, row.Billed, row.InputVat, row.NetCost, row.LineTotal, row.StockAfter, row.ValueAfter]]));
/** What the business owes in its books: a debt is a credit. */
const owedInBooks = async ({ rows }) => Math.round((await rows('journal')).flatMap((entry) => entry.Lines).filter((line) => line.Account === '2010' || line.Account === 2010).reduce((sum, line) => sum + line.Credit - line.Debit, 0) * 100) / 100;

const ODD_BILL = 'Z-9';
const LARGE_BILL = 'Z-10';
const HUGE = 100_000_000_000_000;
const raw = (contentType, data) => ({ op: 'create', contentType, id: id(), data });

/** What an earlier edition took from a stock clerk who sent requests by hand, and this one refuses. */
async function writeOdd(clerk, { item, supplier, boss }) {
  const [level] = (await clerk.rows('stockLevel')).filter((row) => row.Item === item);
  const place = level.Location;
  const send = (steps) => clerk.store.batch(steps, { key: id() });
  const at = (name, data) => ({ op: 'transition', id: level.id, transition: name, data });
  const took = (Kind, BusinessDate = DAY, more = {}) => {
    const line = raw('stockMove', { Kind, Item: item, Location: place, Level: level.id, StockQty: -5, BusinessDate, At: new Date().toISOString(), ...more });
    return [at('Issue', { MoveQty: 5 }), line, at('Settle', { Line: line.id })];
  };
  for (const kind of ['SaleVoid', 'Opening', 'TransferOut', 'ConvertOut']) await send(took(kind));
  await send(took('Adjust', addDays(DAY, 365), { Reason: 'Lost' }));
  const receipt = raw('receipt', { Kind: 'Receipt', Supplier: supplier, Location: place, BusinessDate: DAY, DueDate: DAY, SupplierInvoice: ODD_BILL });
  const line = raw('receiptLine', { Receipt: receipt.id, Supplier: supplier, Item: item, Location: place, BusinessDate: DAY, Unit: 'piece', Factor: 1, Qty: 10, UnitCost: 10, PriceIncludesVat: true, VatRate: 0 });
  await send([receipt, line]);
  const order = raw('purchaseOrder', { Supplier: supplier, Location: place, OrderDate: DAY, ApprovedBy: boss });
  await send([order, raw('purchaseLine', { Order: order.id, Item: item, Unit: 'piece', Factor: 1, Qty: 10, UnitCost: 10 })]);
  return { item, level: level.id, receipt: receipt.id, line: line.id, order: order.id, took, boss };
}

/** An order, a delivery, a payment, a suggested price and a count far above the highest values of this edition. */
async function writeLarge(clerk, { item, supplier }) {
  const [level] = (await clerk.rows('stockLevel')).filter((row) => row.Item === item);
  const place = level.Location;
  const send = (steps) => clerk.store.batch(steps, { key: id() });
  const at = (name, data) => ({ op: 'transition', id: level.id, transition: name, data });
  const goods = { Item: item, Unit: 'piece', Factor: 1, Qty: 1, UnitCost: HUGE };
  const orders = [raw('purchaseOrder', { Supplier: supplier, Location: place, OrderDate: DAY }), raw('purchaseOrder', { Supplier: supplier, Location: place, OrderDate: DAY, TermsDays: 2_000_000_000 })];
  for (const order of orders) await send([order, raw('purchaseLine', { Order: order.id, ...goods })]);
  const receipt = raw('receipt', { Kind: 'Receipt', Supplier: supplier, Location: place, BusinessDate: DAY, DueDate: DAY, SupplierInvoice: LARGE_BILL });
  const line = raw('receiptLine', { Receipt: receipt.id, Supplier: supplier, ...goods, Location: place, BusinessDate: DAY, PriceIncludesVat: true, VatRate: 0, Level: level.id, StockQty: 1 });
  await send([receipt, at('Receive', { MoveQty: 1, GivenValue: HUGE }), line, at('Settle', { Line: line.id })]);
  const suggestion = raw('priceSuggestion', { Item: item, Cost: 1, PriceTyped: HUGE, BusinessDate: DAY, At: new Date().toISOString() });
  const count = raw('stockCount', { Location: place, BusinessDate: DAY, Lines: [{ Item: item, Expected: 1, Counted: HUGE }] });
  await send([suggestion]);
  await send([count]);
  return { orders, receipt, line, suggestion, count };
}

/** What is too large now is refused when it is new, and what was saved before is taken back. */
async function takesLargeBack({ stock }, owner, clerk, { orders: [draft, approved], receipt, line, suggestion, count }, { boss, payment }) {
  // The server answers 400 for the limit of a field and 422 for a rule.
  const tooLarge = (error) => [400, 422].includes(error.status) && /at most/.test(error.message);
  const again = (steps) => assert.rejects(clerk.store.batch(steps.map((step) => ({ ...step, id: id() })), { key: id() }), tooLarge);
  for (const steps of [[suggestion], [count]]) await again(steps);
  const order = raw('purchaseOrder', { Supplier: receipt.data.Supplier, Location: receipt.data.Location, OrderDate: DAY });
  const ordered = (UnitCost) => clerk.store.batch([order, raw('purchaseLine', { Order: order.id, Item: line.data.Item, Unit: 'piece', Factor: 1, Qty: 1, UnitCost })], { key: id() });
  await assert.rejects(ordered(10_000_000.01), tooLarge);
  await ordered(10_000_000);
  await owner.run(stock.approveOrder, { order: approved.id, approvedBy: boss });
  await owner.run(stock.cancelOrder, { order: draft.id, reason: 'Typing error' });
  await owner.run(stock.closeOrder, { order: approved.id, reason: 'Typing error' });
  await owner.run(stock.voidSupplierPayment, { payment, reason: 'Typing error' });
  await owner.run(stock.declinePrice, { suggestion: suggestion.id, reason: 'Typing error' });
  await owner.run(stock.cancelCount, { count: count.id, reason: 'Typing error' });
  assert.equal((await clerk.run(stock.returnToSupplier, { receipt: receipt.id, reason: 'Typing error', lines: [{ line: line.id, qty: 1 }] })).total, HUGE);
  const states = await Promise.all([draft.id, approved.id, payment, suggestion.id, count.id].map(async (entry) => (await owner.store.get(entry)).state));
  assert.deepEqual(states, ['Cancelled', 'Closed', 'Voided', 'Declined', 'Cancelled']);
}

async function showsOdd({ stock, reports }, owner, clerk, { item, level, receipt, line, order, took, boss }) {
  const { rows } = await reports.adjustments(owner.store, { from: DAY, to: DAY });
  assert.deepEqual(rows.filter((row) => row.alone).map((row) => [row.name, row.kind, row.qty]).sort(), ['ConvertOut', 'Opening', 'SaleVoid', 'TransferOut'].map((kind) => ['Wax', kind, -5]));
  for (const steps of [took('SaleVoid'), took('Adjust', addDays(DAY, 365), { Reason: 'Lost' })]) await assert.rejects(clerk.store.batch(steps, { key: id() }), { status: 422 });
  await clerk.run(stock.returnToSupplier, { receipt, reason: 'Never came', lines: [{ line, qty: 10 }] });
  await owner.run(stock.approveOrder, { order, approvedBy: boss });
  await clerk.run(stock.issueStock, { lines: [{ item, qty: 5 }] });
  assert.deepEqual((({ Balance, state }) => [Balance, state])((await owner.rows('stockLevel')).find((row) => row.id === level)), [70, 'Ready']);
}

test('Bills from before an upgrade keep their amounts, and can be sent back, paid, voided and put right after it', live, async () => {
  const [before, now] = [await program(pathToFileURL(`${SUITE_BEFORE}/`)), await program(HERE)];
  assert.notEqual(before.version, now.version);
  const [major, minor, patch] = before.version.split('.').map(Number);
  const savesWithoutVat = major === 0 && (minor < 3 || (minor === 3 && patch <= 17));
  await before.setUpBusiness(plan, (what, text) => assert.notEqual(what, 'differs', text));
  const [oldOwner, phone] = [await before.signIn('olga'), await before.signIn('klaro')];
  const { stock } = before;
  const supplier = (await oldOwner.run(stock.addSupplier, { name: 'Wholesaler', chargesVat: true })).id;
  const goods = async (name, more) => (await oldOwner.run(stock.addItem, { code: name, name, unit: 'piece', price: 112, cost: 56, ...more })).id;
  const [soap, nails, rice] = [await goods('Soap'), await goods('Nails'), await goods('Rice', { vat: 'Exempt' })];
  const cost = (net, gross) => (isRegistered ? net : gross);
  const deliver = (person, commands, supplierInvoice, lines, more) => person.run(commands.receiveDelivery, { supplier, supplierInvoice, includesVat: !isRegistered, lines, ...more });

  // Registered: 10 x 56.00 less 50.50 is 509.50, and 61.14 VAT. Not registered: 10 x 62.72 less 56.56.
  const first = await deliver(phone, stock, 'A-1', [{ item: soap, qty: 10, unitCost: cost(56, 62.72), amountOff: cost(50.5, 56.56) }]);
  // 999 x 1.05 less 0.50 is 1,048.45, and 125.81 VAT. Not registered: 999 x 1.18 less 4.56.
  const large = await deliver(phone, stock, 'A-2', [{ item: nails, qty: 999, unitCost: cost(1.05, 1.18), amountOff: cost(0.5, 4.56) }]);
  assert.deepEqual([first.total, large.total], [570.64, 1174.26]);
  const [firstLine] = await linesOf(phone, first.id);
  // 285.32 for half.
  assert.equal((await phone.run(stock.returnToSupplier, { receipt: first.id, reason: 'Wet', lines: [{ line: firstLine.id, qty: 5 }] })).total, 285.32);
  // Seven at 3.33 with VAT is 23.31 and 2.50 VAT. Five sent back one by one took 0.36 each, 1.80, where 1.79 is their part.
  const tape = await goods('Tape');
  const small = await deliver(phone, stock, 'A-5', [{ item: tape, qty: 7, unitCost: 3.33 }], { includesVat: true });
  const [smallLine] = await linesOf(phone, small.id);
  for (let count = 0; count < 5; count++) await phone.run(stock.returnToSupplier, { receipt: small.id, reason: 'Wet', lines: [{ line: smallLine.id, qty: 1 }] });
  const withBacks = async ({ rows }, { id: from }) => (await rows('receiptLine')).filter((line) => [line.id, line.ReturnOf].includes(from));
  const sumsOf = (lines) => ['LineTotal', 'InputVat', 'NetCost'].map((field) => Math.round(lines.reduce((sum, line) => sum + line[field], 0) * 100) / 100 + 0);
  // 23.31 - 16.65 = 6.66 with 2.50 - 1.80 = 0.70 VAT, or with 2.50 - 1.79 = 0.71 since each part gives back what is left of it.
  const taxLeft = savesWithoutVat ? [0.7, 5.96] : [0.71, 5.95];
  assert.deepEqual(sumsOf(await withBacks(phone, smallLine)), isRegistered ? [6.66, ...taxLeft] : [6.66, 0, 6.66]);
  const boss = (await oldOwner.rows('staff')).find((row) => row.Position === 'Owner').id;
  const order = await oldOwner.run(stock.createOrder, { supplier, lines: [{ item: soap, qty: 10, unitCost: cost(56, 62.72) }], approvedBy: boss });
  const [orderLine] = (await oldOwner.rows('purchaseLine')).filter((line) => line.Order === order.id);
  assert.equal((await deliver(phone, stock, 'A-3', [{ orderLine: orderLine.id, qty: 5 }], { order: order.id })).total, 313.6);

  // The mistake: 10 x 56.00 with VAT on top, saved without the VAT.
  const { steps, result: wrong } = await stock.receiveDelivery(phone.store, { supplier, supplierInvoice: 'A-4', ...(savesWithoutVat ? {} : { includesVat: true }), lines: [{ item: soap, qty: 10, unitCost: 56 }] }, phone.ctx());
  const wrongLine = steps.find((step) => step.contentType === 'receiptLine');
  if (savesWithoutVat) {
    Object.assign(wrongLine.data, { PriceIncludesVat: false, VatRate: 0, TaxSetting: undefined });
    Object.assign(steps.find((step) => step.transition === 'Receive').data, { GivenValue: 560 });
  }
  await phone.store.batch(steps, { key: id() });
  await oldOwner.run(stock.adjustStock, { reason: 'OwnUse', lines: [{ item: soap, qty: -18 }] });

  const [bank] = (await oldOwner.rows('payMethod')).filter((row) => row.Kind === 'Cheque');
  const pay = (person, commands, receipt, amount) => person.run(commands.paySupplier, { supplier, receipt, method: bank.id, amount, chequeNumber: id().slice(0, 8) });
  const paid = await pay(oldOwner, stock, large.id, 174.26);
  await oldOwner.run(stock.postDay, { date: DAY });
  const [linesBefore, billsBefore, booksBefore] = [figures(await oldOwner.rows('receiptLine')), await before.bills(oldOwner.store), await owedInBooks(oldOwner)];
  assert.equal(Object.keys(linesBefore).length, 11);
  assert.deepEqual(Object.values(billsBefore).map(([total]) => total).sort((a, b) => a - b), [23.31, 313.6, 560, 570.64, 1174.26]);

  // Cash from the drawer with another date than its shift, which a later edition refuses.
  const other = (await oldOwner.run(stock.addSupplier, { name: 'Ice man' })).id;
  const { id: shift } = await oldOwner.run(before.till.openShift, { drawer: 'Front', cashier: boss, openingCash: 1000 });
  const fromDrawer = async (person, commands, date) => {
    const { steps: made } = await commands.paySupplier(person.store, { supplier: other, method: 'Cash', amount: 100, fromDrawer: true, advance: true }, person.ctx({ shift }));
    const payment = made.find((step) => step.contentType === 'supplierPayment');
    payment.data.BusinessDate = date;
    await person.store.batch(made, { key: id() });
    return payment.id;
  };
  const [DAY_BEFORE, DAY_AFTER] = [addDays(DAY, -1), addDays(DAY, 1)];
  const dated = [];
  for (const date of [DAY_BEFORE, DAY_AFTER, DAY_BEFORE]) dated.push([await fromDrawer(oldOwner, stock, date), date]);

  const odd = await writeOdd(phone, { item: await goods('Wax', { opening: { qty: 100 } }), supplier: other, boss });

  // Nothing is left of these goods, so the large value does not mix with that of others.
  const heavy = await goods('Heavy', { opening: { qty: 1 } });
  await oldOwner.run(stock.adjustStock, { reason: 'OwnUse', lines: [{ item: heavy, qty: -1 }] });
  const tooLarge = await writeLarge(phone, { item: heavy, supplier: other });
  const tooMuch = (await oldOwner.run(stock.addSupplier, { name: 'Typing error' })).id;
  const { id: payment } = await oldOwner.run(stock.paySupplier, { supplier: tooMuch, method: bank.id, amount: HUGE, chequeNumber: 'C-999', advance: true });

  const told = [];
  await now.setUpBusiness({ ...plan, upgrade: true }, (what, text) => { assert.notEqual(what, 'differs', text); told.push(text); });
  assert.ok(told.some((text) => text.includes(`${now.version}, in place of ${before.version}`)), told.join('\n'));

  const owner = await now.signIn('olga');
  const clerk = await now.signIn('klaro');
  await takesLargeBack(now, owner, clerk, tooLarge, { boss, payment });
  await showsOdd(now, owner, clerk, odd);
  const { [ODD_BILL]: oddBill, [LARGE_BILL]: largeBill, ...billsAfter } = await now.bills(owner.store);
  assert.deepEqual([oddBill[1], largeBill[1]], [0, 0]);
  const linesAfter = figures((await owner.rows('receiptLine')).filter((line) => ![odd.item, heavy].includes(line.Item)));
  assert.deepEqual(linesAfter, linesBefore);
  assert.deepEqual(billsAfter, billsBefore);
  const owed = async () => Math.round(Object.values(await now.bills(owner.store)).reduce((sum, [, balance]) => sum + balance, 0) * 100) / 100;
  // 570.64 - 285.32 + 1,174.26 - 174.26 + 313.60 + 560.00 = 2,158.92, and 6.66 for the tape.
  assert.deepEqual([await owed(), booksBefore], [2165.58, 2165.58]);

  for (const date of [DAY_BEFORE, DAY_AFTER]) await assert.rejects(fromDrawer(owner, now.stock, date), (error) => error.status === 422 && /belongs to the day of its shift/.test(error.message));
  const isAt = async (payment) => { const { state, data } = await owner.store.get(payment); return [state, data.BusinessDate]; };
  for (const [payment, date] of dated) assert.deepEqual(await isAt(payment), ['Posted', date]);
  for (const [payment, date] of dated.slice(0, 2)) {
    await owner.run(now.stock.voidSupplierPayment, { payment, reason: 'Wrong supplier' });
    assert.deepEqual(await isAt(payment), ['Voided', date]);
  }
  await owner.run(now.till.closeShift, { shift, counted: { cash: 900 } }, { shift });
  await assert.rejects(owner.run(now.stock.voidSupplierPayment, { payment: dated[2][0], reason: 'Late' }), /The shift that paid this is closed/);

  for (const qty of [1, 1]) await clerk.run(now.stock.returnToSupplier, { receipt: small.id, reason: 'Wet', lines: [{ line: smallLine.id, qty }] });
  const tapes = await withBacks(owner, smallLine);
  assert.equal(tapes.length, 8);
  assert.deepEqual(sumsOf(tapes), [0, 0, 0]);

  await assert.rejects(clerk.run(now.stock.returnToSupplier, { receipt: first.id, reason: 'Wet', lines: [{ line: firstLine.id, qty: 6 }] }), /Only 5 of Soap/);
  assert.equal((await clerk.run(now.stock.returnToSupplier, { receipt: first.id, reason: 'Wet', lines: [{ line: firstLine.id, qty: 5 }] })).total, 285.32);
  const [largeLine] = await linesOf(owner, large.id);
  const parts = [];
  for (const qty of [333, 665, 1]) parts.push((await clerk.run(now.stock.returnToSupplier, { receipt: large.id, reason: 'Rust', lines: [{ line: largeLine.id, qty }] })).total);
  assert.equal(Math.round(parts.reduce((sum, amount) => sum + amount, 0) * 100) / 100, 1174.26, String(parts));
  for (const [line, count] of [[firstLine, 3], [largeLine, 4]]) {
    const all = await withBacks(owner, line);
    assert.deepEqual([all.length, ...sumsOf(all)], [count, 0, 0, 0]);
  }
  const rest = await deliver(clerk, now.stock, 'B-3', [{ orderLine: orderLine.id, qty: 5 }], { order: order.id });
  assert.deepEqual([rest.total, rest.orderComplete], [313.6, true]);
  await owner.run(now.stock.voidSupplierPayment, { payment: paid.id, reason: 'Wrong cheque' });
  // Of the old bills 313.60 and 560.00 are left, and 313.60 of the new one.
  assert.equal(await owed(), 1187.2);
  const again = await pay(owner, now.stock, wrong.id, 100);
  assert.equal(await owed(), 1087.2);
  await owner.run(now.stock.voidSupplierPayment, { payment: again.id, reason: 'Test' });

  // Put right: the bill as it is on the paper first, then the wrong one goes back whole, so there are always goods enough.
  const right = (number) => deliver(clerk, now.stock, number, [{ item: soap, qty: 10, unitCost: cost(56, 62.72) }]);
  await assert.rejects(right('A-4'), (error) => error.status === 409);
  assert.equal((await right('A-4 corrected')).total, 627.2);
  assert.equal((await clerk.run(now.stock.returnToSupplier, { receipt: wrong.id, reason: 'VAT was left out', lines: [{ line: wrongLine.id, qty: 10 }] })).total, 560);
  assert.equal(await owed(), 1254.4);
  await owner.run(now.stock.postDay, { date: DAY });
  assert.equal(await owedInBooks(owner), 1254.4);
  // 10 + 5 + 10 came, 5 went back and 18 were used; then 5 went back, 5 and 10 came and 10 went back.
  const onHand = (await owner.rows('stockLevel')).find((level) => level.Item === soap);
  assert.deepEqual([onHand.Balance, onHand.state], [2, 'Ready']);

  // A phone that still shows the earlier screens.
  assert.equal((await deliver(phone, stock, 'C-1', [{ item: soap, qty: 1, unitCost: cost(56, 62.72) }])).total, 62.72);
  if (isRegistered) {
    const onTop = () => deliver(phone, stock, 'C-2', [{ item: soap, qty: 1, unitCost: 56 }, { item: rice, qty: 1, unitCost: 40 }]);
    if (savesWithoutVat) await assert.rejects(onTop(), (error) => {
      assert.match(error.message, /VAT on top.*older than the server: close it and open it again, twice if needed/);
      return error.status === 422;
    });
    const last = savesWithoutVat ? await deliver(phone, stock, 'C-2', [{ item: soap, qty: 1, unitCost: 62.72 }, { item: rice, qty: 1, unitCost: 40 }], { includesVat: true }) : await onTop();
    assert.equal(last.total, 102.72);
  }
});
