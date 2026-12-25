// What edition 0.3.49 added to a shop that is in use: lots and expiry dates, the project of an order, numbers for corrections, and the owner's setting for
// goods taken off an unsaved sale. The server is upgraded, and somebody still has a page of the earlier edition open. Skipped unless an empty server and
// the folder of an earlier edition without all that are named, such as 0.3.33 of commit a5b76b8.
//   git worktree add /tmp/earlier a5b76b8
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_BEFORE=/tmp/earlier/examples/small-business-suite SUITE_PASSWORD=<of admin> \
//     node --test tests/inventory-details-server.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { randomUUID as id } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { addDays } from '../web/shell/dates.mjs';
import { readAdjustments, readExpiry } from '../web/parts/inventory/screens/data.mjs';

const { SUITE_SERVER, SUITE_BEFORE, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER && SUITE_BEFORE ? false : 'SUITE_SERVER or SUITE_BEFORE is not set', timeout: 600000 };
const HERE = new URL('..', import.meta.url).href;
const DAY = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);
const password = `${SUITE_PASSWORD}-staff`;
const plan = {
  server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Shop' },
  staff: 'Name,Position,SignIn\nOlga Sy,Owner,olga\nSergio Tan,Supervisor,sergio\nKlaro Go,Stock clerk,klaro\nCarlo Lim,Cashier,carlo\n', passwords: () => ({ for: () => password }),
};

/** The program as it is in one folder, with somebody signed in to it. */
async function program(folder) {
  const part = (path) => import(new URL(path, folder).href);
  const [{ ApiStore }, { run: send }, stock, { adjustWithNote }, { setUpBusiness }] = await Promise.all(['web/engine/api-store.mjs', 'web/engine/run.mjs', 'web/parts/inventory/commands.mjs', 'web/parts/inventory/screens/together.mjs', 'tools/setup-business.mjs'].map(part));
  const packageDocument = JSON.parse(readFileSync(new URL('package/dist/shop.json', folder), 'utf8'));
  const signIn = async (name) => {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument });
    await store.login(`${name}@staff.invalid`, password);
    const run = async (command, input) => (await send(store, command, input, { now: new Date(), businessDate: DAY, user: store.user, settings: {}, id })).result;
    return { store, run, rows: async (type, where) => (await store.list(type, { where })).map((entry) => ({ ...entry.data, id: entry.id, state: entry.state })) };
  };
  return { stock, adjustWithNote, setUpBusiness, signIn, packageDocument };
}

const refused = (words) => (error) => error.status === 422 && words.test(error.message) || assert.fail(`${error.status}: ${error.message}`);
const kinds = (rows) => rows.map(({ Lot, ExpiresOn, Qty }) => [Lot ?? null, ExpiresOn ?? null, Qty]);

/** What stands on the server when the new edition comes. */
async function workBefore({ stock, adjustWithNote }, owner, clerk) {
  const supplier = (await owner.run(stock.addSupplier, { name: 'Valley Dairy' })).id;
  const items = {};
  for (const name of ['Milk', 'Syrup', 'Cocoa', 'Flour', 'Sugar']) items[name] = (await owner.run(stock.addItem, { code: name, name, unit: 'piece', price: 120, cost: 96, opening: { qty: 50 } })).id;
  await clerk.run(adjustWithNote, { reason: 'Damaged', note: 'Before', lines: [{ item: items.Milk, qty: -1 }] });
  const delivery = await clerk.run(stock.receiveDelivery, { supplier, lines: [{ item: items.Milk, qty: 4, unitCost: 96 }] });
  return { supplier, items, delivery: delivery.id };
}

test('What the new edition adds is kept by the server, also beside a page of the earlier edition', live, async (t) => {
  const [before, now] = [await program(pathToFileURL(`${SUITE_BEFORE}/`)), await program(HERE)];
  assert.ok(!before.packageDocument.contentTypes.stockCorrection && now.packageDocument.contentTypes.stockCorrection, 'the earlier edition has no corrections with a number');
  await before.setUpBusiness(plan, (what, text) => assert.notEqual(what, 'differs', text));
  const [oldOwner, oldClerk] = [await before.signIn('olga'), await before.signIn('klaro')];
  const { supplier, items, delivery } = await workBefore(before, oldOwner, oldClerk);
  await now.setUpBusiness({ ...plan, upgrade: true }, (what, text) => assert.notEqual(what, 'differs', text));

  const [owner, boss, clerk, cashier] = [await now.signIn('olga'), await now.signIn('sergio'), await now.signIn('klaro'), await now.signIn('carlo')];
  const { stock } = now;
  const linesOf = (receipt) => owner.rows('receiptLine', { Receipt: receipt });
  const boughtFor = async (entry) => (await owner.store.get(entry)).data.BoughtFor;
  const [soon, later] = [addDays(DAY, 20), addDays(DAY, 60)];
  let dated;

  await t.test('A delivery keeps lot and expiry date, and what goes back has them too', async () => {
    dated = (await clerk.run(stock.receiveDelivery, { supplier, lines: [{ item: items.Milk, qty: 5, unitCost: 96, lot: ' L-77 ', expiresOn: later }, { item: items.Milk, qty: 3, unitCost: 96, lot: 'L-78', expiresOn: soon }, { item: items.Syrup, qty: 1, unitCost: 40 }] })).id;
    const lines = await linesOf(dated);
    assert.deepEqual(kinds(lines).sort(), [[null, null, 1], ['L-77', later, 5], ['L-78', soon, 3]].sort());
    const back = await clerk.run(stock.returnToSupplier, { receipt: dated, reason: 'Leaking', lines: [{ line: lines.find((line) => line.Lot === 'L-77').id, qty: 2 }] });
    assert.deepEqual(kinds(await linesOf(back.id)), [['L-77', later, -2]]);
    const { rows } = await readExpiry(owner.store, DAY);
    assert.deepEqual(rows.map((row) => [row.lot, row.days, row.qty]), [['L-78', 20, 3], ['L-77', 60, 3]]);
  });

  await t.test('The server refuses an expiry date that is no day of the calendar', async () => {
    const wrong = async (store, input, ctx) => {
      const made = await stock.receiveDelivery(store, input, ctx);
      made.steps.find((step) => step.contentType === 'receiptLine').data.ExpiresOn = `${DAY.slice(0, 4)}-02-30`;
      return made;
    };
    const count = (await owner.rows('receipt')).length;
    await assert.rejects(clerk.run(wrong, { supplier, lines: [{ item: items.Milk, qty: 5, unitCost: 96 }] }), refused(/expiry date/i));
    assert.equal((await owner.rows('receipt')).length, count);
  });

  const order = async (more) => {
    const made = await owner.run(stock.createOrder, { supplier, boughtFor: ' Reyes house ', lines: [{ item: items.Cocoa, qty: 4, unitCost: 96 }], ...more });
    await owner.run(stock.approveOrder, { order: made.id, approvedBy: (await owner.rows('staff')).find((row) => row.Position === 'Owner').id });
    const [line] = await owner.rows('purchaseLine', { Order: made.id });
    return { order: made.id, line: line.id };
  };
  await t.test('The project of an order goes with the delivery made from it', async () => {
    const made = await order();
    assert.equal(await boughtFor(made.order), 'Reyes house');
    const come = await clerk.run(stock.receiveDelivery, { supplier, order: made.order, lines: [{ orderLine: made.line, qty: 4 }] });
    assert.equal(await boughtFor(come.id), 'Reyes house');
  });

  const corrected = async () => (await readAdjustments(owner.store, { from: DAY, to: DAY })).lines.filter((row) => row.kind === 'Adjust');
  await t.test('Corrections made at the same moment get a number each, and none is left out', async () => {
    const people = [clerk, boss, owner];
    const names = Object.keys(items);
    await Promise.all(names.map((name, index) => people[index % 3].run(now.adjustWithNote, { reason: 'Damaged', note: `Fell ${name}`, lines: [{ item: items[name], qty: -1 }] })));
    const numbers = (await owner.rows('stockCorrection')).map((row) => row.Number).sort();
    assert.equal(numbers.length, 5);
    assert.deepEqual(numbers.map((number) => Number(/^AJ-.*?(\d+)$/.exec(number)?.[1])), [1, 2, 3, 4, 5], String(numbers));
    const rows = await corrected();
    assert.deepEqual(rows.map((row) => row.number).sort(), ['', ...numbers], 'the one from before the upgrade is listed without a number');
    const old = rows.find((row) => row.number === '');
    assert.deepEqual([old.name, old.qty, old.person], ['Milk', -1, 'Klaro Go']);
  });

  await t.test('A movement cannot borrow the paper of a correction with another reason', async () => {
    const borrowed = async (store, input, ctx) => {
      const made = await stock.adjustStock(store, input, ctx);
      made.steps.find((step) => step.contentType === 'stockMove').data.Reason = 'Expired';
      return made;
    };
    await assert.rejects(clerk.run(borrowed, { reason: 'Damaged', lines: [{ item: items.Syrup, qty: -1 }] }), refused(/names a correction has its place, its date and its reason/));
    assert.equal((await owner.rows('stockCorrection')).length, 5, 'no number is used up');
  });

  await t.test('A page of the earlier edition that is still open goes on, and what it does not know is not lost', async () => {
    await oldClerk.run(before.adjustWithNote, { reason: 'Lost', note: 'Old page', lines: [{ item: items.Flour, qty: -2 }] });
    const rows = (await corrected()).filter((row) => row.name === 'Flour' && row.qty === -2);
    assert.deepEqual(rows.map((row) => [row.number, row.person]), [['', 'Klaro Go']]);

    const line = (await linesOf(dated)).find((row) => row.Lot === 'L-78');
    await oldClerk.run(before.stock.returnToSupplier, { receipt: dated, reason: 'Leaking', lines: [{ line: line.id, qty: 1 }] });
    assert.deepEqual((await readExpiry(owner.store, DAY)).rows.map((row) => [row.lot, row.qty]), [['L-78', 2], ['L-77', 3]], 'what went back is off its lot, though the old page did not write the lot');

    const made = await order();
    await oldClerk.run(before.stock.receiveDelivery, { supplier, order: made.order, lines: [{ orderLine: made.line, qty: 4 }] });
    assert.deepEqual([(await owner.store.get(made.order)).state, await boughtFor(made.order)], ['Closed', 'Reyes house']);
    const [ofBefore] = await oldClerk.rows('receiptLine', { Receipt: delivery });
    await clerk.run(stock.returnToSupplier, { receipt: delivery, reason: 'Wet', lines: [{ line: ofBefore.id, qty: 4 }] });
    const { rows: wrong, checked } = await (await import('../web/parts/inventory/reports.mjs')).checkStock(owner.store);
    assert.ok(checked >= 5);
    assert.deepEqual(wrong, []);
  });

  await t.test('Goods taken off an unsaved sale need a supervisor until the owner says otherwise, and only the owner can', async () => {
    const setting = async (person) => (await person.store.list('shopSetting'))[0];
    const entry = await setting(owner);
    assert.equal(entry.data.UnsavedNeedsApproval ?? null, null, 'the upgrade does not switch it off');
    const change = (person, data) => person.store.update(entry.id, { ...entry.data, ...data });
    for (const person of [boss, cashier, clerk]) await assert.rejects(change(person, { UnsavedNeedsApproval: false }), { status: 403 });
    await change(owner, { UnsavedNeedsApproval: false });
    assert.equal((await setting(cashier)).data.UnsavedNeedsApproval, false, 'the till reads it');
    const seen = await setting(oldOwner);
    await oldOwner.store.update(seen.id, { ...seen.data, CreditDays: 21 });
    const after = (await setting(cashier)).data;
    assert.deepEqual([after.UnsavedNeedsApproval, after.CreditDays], [false, 21], 'an old page of the owner changes something else and leaves it');
  });
});
