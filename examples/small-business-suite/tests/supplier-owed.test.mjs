// What is owed to a supplier is one sum wherever it is said, in a business with a stock and with projects: "Owed to suppliers" by supplier and by bill,
// the list of suppliers, the page of one, its statement, the payment, and accounts payable in the books.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as books from '../web/parts/books/commands.mjs';
import { CODES } from '../web/parts/books/chart.mjs';
import { balanceSheet, trialBalance } from '../web/parts/books/reports.mjs';
import * as building from '../web/parts/construction/commands.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import { payables, supplierStatement } from '../web/parts/inventory/reports.mjs';
import { readSuppliers } from '../web/parts/inventory/screens/data.mjs';
import { signedProject } from './construction-helper.mjs';
import { DAY, openShop, refuses } from './pos-helper.mjs';


/** A business with one project and two suppliers: the hardware is paid in thirty days, the rental yard at once. */
async function builder() {
  const shop = await openShop({ packageName: 'full', goods: { nails: { price: 60, cost: 40, opening: 10 } } });
  shop.as('owner');
  const { project } = await signedProject({ store: shop.store, do: (command, input) => shop.run(command, input) });
  const hardware = (await shop.run(stock.addSupplier, { name: 'Mabini Hardware', termsDays: 30 })).id;
  const rental = (await shop.run(stock.addSupplier, { name: 'Rental yard' })).id;
  const buy = (supplier, description, rate, more = {}) => shop.run(building.addCost, { project, kind: 'Material', description, rate, vatRate: 0, paidFrom: 'Payable', supplier, ...more });
  const pay = (supplier, amount, more = {}) => shop.run(stock.paySupplier, { supplier, amount, method: shop.methods.Cash, ...more });
  /** A cost as an earlier edition saved it, with the name of the shop in words only. */
  const old = async (Rate, Party) => {
    const id = crypto.randomUUID();
    await shop.store.batch([{ op: 'create', contentType: 'projectCost', id, data: { Project: project, Kind: 'Material', BusinessDate: DAY, Period: DAY.slice(0, 7), Description: 'Gravel', Party, Qty: 1, Unit: 'lot', Rate, PriceIncludesVat: true, VatRate: 0, PaidFrom: 'Payable' } }]);
    return id;
  };
  return { shop, project, hardware, rental, buy, pay, old };
}

async function post(shop, date = DAY) {
  await shop.run(stock.postDay, { date });
  await shop.run(building.postDay, { date });
}

const sum = (rows, key) => Math.round(rows.reduce((total, row) => total + row[key], 0) * 100) / 100;

/** The same sum from every place that says it, each under its own name. */
async function saidEverywhere(shop) {
  const ctx = shop.ctx();
  const [report, list, trial, sheet] = await Promise.all([payables(shop.store, { date: shop.day }, ctx), readSuppliers(shop.store, ctx), trialBalance(shop.store, { to: shop.day }), balanceSheet(shop.store, { to: shop.day })]);
  assert.ok(report.rows.length > 0 && list.rows.length > 0);
  const unnamed = report.rows.find((row) => row.supplier === '')?.total ?? 0;
  const statements = await Promise.all(list.rows.map(async (row) => ({ closing: (await supplierStatement(shop.store, { supplier: row.id, to: shop.day })).closing })));
  const payable = trial.rows.find((row) => row.code === CODES.payable);
  const ahead = sum(report.rows.map((row) => ({ less: row.total - sum(row.bills, 'balance') })), 'less');
  return {
    report: report.totals.total, 'by supplier': sum(report.rows, 'total'), 'by bill': sum(report.rows.flatMap((row) => row.bills), 'balance') + ahead,
    'list of suppliers': Math.round((sum(list.rows, 'owed') + list.unnamed.owed) * 100) / 100, statements: Math.round((sum(statements, 'closing') + unnamed) * 100) / 100,
    'trial balance': payable.credit - payable.debit, 'balance sheet': sheet.liabilities.groups.flatMap((group) => group.rows).find((row) => row.code === CODES.payable).amount,
  };
}

const everywhere = (amount) => Object.fromEntries(['report', 'by supplier', 'by bill', 'list of suppliers', 'statements', 'trial balance', 'balance sheet'].map((place) => [place, amount]));

test('Every place that says what is owed to suppliers says the same, with a stock and with projects', async () => {
  const { shop, hardware, rental, buy, pay, old } = await builder();
  await shop.run(stock.receiveDelivery, { supplier: hardware, lines: [shop.line('nails', 4, { unitCost: 125 })] });
  await buy(hardware, 'Cement', 268.8, { qty: 80, unit: 'bag' });
  const mixer = await buy(rental, 'Concrete mixer', 3000);
  const wrong = await buy(rental, 'Vibrator', 450);
  await shop.run(building.reverseCost, { cost: wrong.id, reason: 'Never came' });
  await old(1000, 'Old hardware');
  await post(shop);
  // 500.00 for nails, 80 x 268.80 = 21,504.00 for cement, 3,000.00 for the mixer, and 1,000.00 nobody is named for.
  assert.deepEqual(await saidEverywhere(shop), everywhere(26004));
  // Paid in parts: 5,504.00 to the hardware pays the nails and 5,004.00 of the cement, and 1,000.00 of the mixer.
  assert.equal((await pay(hardware, 5504)).balance, 16500);
  assert.equal((await pay(rental, 1000, { cost: mixer.id })).balance, 2000);
  await post(shop);
  assert.deepEqual(await saidEverywhere(shop), everywhere(19500));
  const { rows } = await payables(shop.store, { date: DAY }, shop.ctx());
  assert.deepEqual(rows.map((row) => [row.name, row.total, row.bills.length]), [['Mabini Hardware', 16500, 1], ['No supplier named', 1000, 1], ['Rental yard', 2000, 1]]);
  const [cement] = rows[0].bills;
  assert.deepEqual([cement.what, cement.due, cement.total, cement.paid, cement.balance], ['Cement', '2026-08-05', 21504, 5004, 16500]);
});

test('A cost on account asks for the supplier, and the due day follows from the days the supplier gives', async () => {
  const { shop, hardware, rental, buy, project } = await builder();
  await refuses(buy(undefined, 'Cement', 100), /supplier/);
  const { id } = await buy(hardware, 'Cement', 100);
  const { data } = await shop.store.get(id);
  assert.deepEqual([data.Supplier, data.Party, data.DueDate], [hardware, 'Mabini Hardware', '2026-08-05']);
  // Paid at once, nobody is owed, so a name in words is enough.
  const cash = await buy(undefined, 'Sand', 100, { paidFrom: 'Bank', party: 'Sari-sari store' });
  assert.equal((await shop.store.get(cash.id)).data.Supplier, undefined);
  await refuses(shop.run(building.addLabourDay, { project, paidFrom: 'Payable', rows: [{ worker: 'x' }] }), /how the wages are paid/);
  assert.equal((await supplierStatement(shop.store, { supplier: rental })).rows.length, 0);
});

test('An old cost without a supplier can be given one, once, and is paid like the others', async () => {
  const { shop, hardware, rental, old, pay } = await builder();
  const [first, second] = [await old(1000, 'Old hardware'), await old(250, 'Old hardware')];
  await post(shop);
  const unnamed = async () => (await payables(shop.store, { date: DAY }, shop.ctx())).rows.find((row) => row.supplier === '');
  assert.deepEqual((await unnamed()).bills.map((bill) => [bill.balance, bill.party]).sort((a, b) => b[0] - a[0]), [[1000, 'Old hardware'], [250, 'Old hardware']]);
  await shop.run(building.nameSupplier, { costs: [first], supplier: hardware });
  assert.equal((await unnamed()).total, 250);
  assert.deepEqual(await saidEverywhere(shop), everywhere(1250));
  await refuses(shop.run(building.nameSupplier, { costs: [first], supplier: rental }), /already/);
  assert.equal((await pay(hardware, 1000, { cost: first })).balance, 0);
  await refuses(pay(hardware, 100, { cost: second }), /owed/);
  // Taken back after it was paid, it leaves the money with the supplier for the next bill.
  await shop.run(building.reverseCost, { cost: first, reason: 'Sent back' });
  await post(shop);
  assert.deepEqual(await saidEverywhere(shop), everywhere(-750));
});

test('What was written in the books by hand counts for no named supplier, so the total stays that of the books', async () => {
  const { shop, buy, hardware, old } = await builder();
  await shop.run(books.openingBalances, { lines: [{ account: CODES.bank, debit: 90000, credit: 0 }, { account: CODES.payable, debit: 0, credit: 85000 }] });
  await old(1000, 'Old hardware');
  await buy(hardware, 'Cement', 300);
  await shop.run(books.payVoucher, { paidFrom: CODES.bank, payee: 'Old hardware', purpose: 'Bills from before', lines: [{ account: CODES.payable, amount: 85600 }] });
  await post(shop);
  // 85,000.00 and 1,000.00 less 85,600.00 is 400.00, and 300.00 is owed to the hardware.
  assert.deepEqual(await saidEverywhere(shop), everywhere(700));
});

test('An old cost that a voucher paid, all of it or a part, is not given a supplier who would then be owed it again', async () => {
  const { shop, hardware, old } = await builder();
  const [first, second] = [await old(1000, 'Old hardware'), await old(500, 'Old hardware')];
  await shop.run(books.payVoucher, { paidFrom: CODES.bank, payee: 'Old hardware', purpose: 'Gravel', lines: [{ account: CODES.payable, amount: 900 }] });
  const { unnamed } = await readSuppliers(shop.store, shop.ctx());
  const [part] = unnamed.bills.filter((bill) => bill.paid > 0);
  assert.equal(unnamed.owed, 600);
  assert.ok([first, second].includes(part.id));
  await refuses(shop.run(building.nameSupplier, { costs: [part.id], supplier: hardware }), /already paid.*voucher/);
  for (const bill of unnamed.bills.filter((row) => row.paid === 0)) await shop.run(building.nameSupplier, { costs: [bill.id], supplier: hardware });
  await post(shop);
  assert.deepEqual(await saidEverywhere(shop), everywhere(600));
});

test('The server holds a payment and a name to the right supplier', async () => {
  const { shop, hardware, rental, buy, old } = await builder();
  const { id: cement } = await buy(hardware, 'Cement', 300);
  const nameless = await old(100, 'Old hardware');
  const step = (contentType, data) => [{ op: 'create', contentType, id: crypto.randomUUID(), data }];
  const paid = (Supplier, Cost) => step('supplierPayment', { Supplier, Cost, Method: shop.methods.Cash, MethodKind: 'Cash', Amount: 10, Seq: 1, BusinessDate: DAY, Period: DAY.slice(0, 7), PaidAt: shop.clock.now.toISOString() });
  await refuses(shop.store.batch(paid(rental, cement)), /another supplier/);
  await refuses(shop.store.batch(paid(rental, nameless)), /another supplier/);
  const named = (Cost, Supplier = hardware) => step('costSupplier', { Cost, Supplier, DueDate: DAY });
  await refuses(shop.store.batch(named(cement)), /names its supplier/);
  await shop.store.batch(named(nameless));
  await assert.rejects(shop.store.batch(named(nameless, rental)), { status: 409 });
  await refuses(shop.store.batch(step('projectCost', { ...(await shop.store.get(cement)).data, PaidFrom: 'Bank' })), /on account/);
  await shop.store.batch(paid(hardware, nameless));
});

test('A shop without projects says what it said before', async () => {
  const shop = await openShop({ goods: { nails: { price: 60, cost: 40 } } });
  shop.as('owner');
  const supplier = (await shop.run(stock.addSupplier, { name: 'Bohol Grocers', termsDays: 30 })).id;
  await shop.run(stock.receiveDelivery, { supplier, lines: [shop.line('nails', 4, { unitCost: 125 })] });
  await shop.run(books.openingBalances, { lines: [{ account: CODES.bank, debit: 100, credit: 0 }, { account: CODES.payable, debit: 0, credit: 100 }] });
  const { rows, totals } = await payables(shop.store, { date: DAY }, shop.ctx());
  assert.deepEqual([rows.map((row) => row.name), totals.total], [['Bohol Grocers'], 500]);
});
