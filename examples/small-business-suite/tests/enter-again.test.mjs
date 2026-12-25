// Money taken or paid on a device without internet, while another device wrote on the same account: refused for its place, and entered again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { MemoryPersistence } from '../web/engine/local-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { run } from '../web/engine/run.mjs';
import { setUpShop, submit } from '../web/demo/shop.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import * as site from '../web/parts/construction/commands.mjs';
import * as desk from '../web/parts/hotel/commands.mjs';
import { canEnterAgain, sendAgainAs, workOutAgain } from '../web/shell/enter-again.mjs';
import { closedShiftOf, moveToShift } from '../web/shell/closed-shift.mjs';
import { FakeServer } from './fixtures/fake-server.mjs';
import { packageDocument, selfTransitions } from './pos-helper.mjs';

const DAY = '2026-07-06';
const suite = packageDocument('full');
const id = () => crypto.randomUUID();
const person = (name, role) => ({ id: id(), name, roles: [role] });
const noon = new Date(`${DAY}T03:00:00Z`);

/** Two people on two devices, both with all of a small business on them. */
async function business() {
  const [setup, ann, ben, cara] = [person('setup', 'SuperAdmin'), person('ann', 'Owner'), person('ben', 'Owner'), person('cara', 'Bookkeeper')];
  const clock = { now: noon };
  const server = new FakeServer(suite, { users: [setup, ann, ben, cara], selfTransitions, timeZone: 'Asia/Manila', clock: () => clock.now });
  const shop = await setUpShop(server.store, { day: DAY, id, vat: true, belowZero: 'Warn' });
  const ctx = (user, more = {}) => ({ now: clock.now, businessDate: DAY, user: { ...user, role: user.roles[0] }, shift: null, settings: {}, id, ...more });
  server.store.user = setup;
  const cashier = await server.store.get(shop.staff.Cashier);
  await server.store.update(cashier.id, { ...cashier.data, UserId: ann.id });
  await server.store.batch([{ op: 'create', contentType: 'staff', id: id(), data: { Name: 'Ben Reyes', Position: 'Owner', UserId: ben.id } }], { key: id() });
  const device = async (user, persistence = new MemoryPersistence()) => {
    const made = { up: true };
    const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument: suite, fetch: async (...asked) => {
      if (!made.up) throw new TypeError('fetch failed');
      const answer = await server.fetch(...asked);
      if (made.cut && String(asked[0]).endsWith('/contents/batch')) { made.cut = false; made.up = false; throw new TypeError('fetch failed'); }
      return answer;
    } });
    await api.login(user.name, 'x');
    const store = new OfflineStore(api, { packageDocument: suite, persistence, selfTransitions, timeZone: 'Asia/Manila', supervisors: ['Owner', 'Supervisor'], schedule: () => 0, clock: () => clock.now });
    await store.belongTo(user.id);
    for (const type of Object.keys(suite.contentTypes)) if (store.can('read', type)) await store.list(type, { limit: 1000 });
    return Object.assign(made, { store, user, persistence, does: async (command, input, more) => (await run(store, command, input, ctx(user, more))).result, ctx: (more) => ctx(user, more) });
  };
  const onServer = async (type, where) => { server.store.user = setup; return server.store.list(type, { where }); };
  const first = (command, input, more) => { server.store.user = setup; return submit(server.store, command, input, ctx(setup, more)); };
  return { server, shop, clock, first, onServer, device, ann, ben, cara };
}

const refusedOn = (device) => device.store.queue().find((item) => canEnterAgain(item, (type) => device.store.definition(type)));

/** Ann writes without internet, somebody else writes with it, and then Ann is back. */
async function meanwhile(ann, without, others) {
  ann.up = false;
  const made = await without();
  await others();
  ann.up = true;
  await ann.store.sync();
  return made;
}

async function withSupplier() {
  const at = await business();
  const supplier = (await at.first(stock.addSupplier, { name: 'Mabini Trading' })).id;
  const item = (await at.first(stock.addItem, { code: 'A', name: 'Rice', unit: 'sack', price: 100, cost: 50, opening: { location: at.shop.store, qty: 10 } })).id;
  await at.first(stock.receiveDelivery, { supplier, location: at.shop.store, lines: [{ item, qty: 10, unitCost: 100 }] });
  const [ann, ben] = [await at.device(at.ann), await at.device(at.ben)];
  const pay = (device, amount, more) => device.does(stock.paySupplier, { supplier, amount, method: at.shop.methods.Cheque, chequeNumber: `C-${amount}`, reference: `R-${amount}`, ...more });
  return { ...at, supplier, item, ann, ben, owner: at.ben, pay, paid: () => at.onServer('supplierPayment', { Supplier: supplier }) };
}

const facts = ({ data: { Number: number, Seq, ...data } }) => data;

test('A payment to a supplier that lost its place is entered again with the same facts, once', async () => {
  const { server, clock, ann, ben, pay, paid } = await withSupplier();
  const made = await meanwhile(ann, () => pay(ann, 300, { note: 'Paid at the gate', bank: 'BPI' }), () => pay(ben, 200));
  assert.equal((await paid()).length, 1);
  const refused = refusedOn(ann);
  assert.ok(refused);
  clock.now = new Date(noon.getTime() + 86400e3);

  const [sent, before] = [server.posted, JSON.stringify(ann.store.queue())];
  const again = await workOutAgain(ann.store, refused.key, ann.ctx());
  assert.deepEqual([again.amounts, again.meanwhile.map(({ data, sameMoney }) => [data.Amount, sameMoney])], [[800, 500], [[200, false]]]);
  assert.deepEqual([server.posted, JSON.stringify(ann.store.queue())], [sent, before]);

  assert.equal(await sendAgainAs(ann.store, again), 'saved');
  assert.equal(ann.store.queue().length, 0);
  const all = await paid();
  assert.deepEqual(all.map(({ data }) => [data.Seq, data.Amount]).sort(), [[1, 200], [2, 300]]);
  const mine = all.find((entry) => entry.id === made.id);
  const { Note, Bank, ChequeNumber, Reference, BusinessDate, PaidAt } = facts(mine);
  assert.deepEqual({ Note, Bank, ChequeNumber, Reference, BusinessDate, PaidAt }, { Note: 'Paid at the gate', Bank: 'BPI', ChequeNumber: 'C-300', Reference: 'R-300', BusinessDate: DAY, PaidAt: noon.toISOString() });
});

test('When nothing is owed any more it says so, and the entry stays as it was', async () => {
  const { server, ann, ben, pay, paid } = await withSupplier();
  await meanwhile(ann, () => pay(ann, 1000), () => pay(ben, 1000));
  const { key } = refusedOn(ann);
  const [sent, before] = [server.posted, JSON.stringify(ann.store.queue())];
  await assert.rejects(workOutAgain(ann.store, key, ann.ctx()), /Only PHP 0\.00 is owed/);
  assert.deepEqual([server.posted, JSON.stringify(ann.store.queue()), (await paid()).length], [sent, before, 1]);
});

test('The same amount entered by somebody else is pointed out, for it may be the same money', async () => {
  const { ann, ben, pay } = await withSupplier();
  await meanwhile(ann, () => pay(ann, 300), async () => { await pay(ben, 300); await pay(ben, 50); });
  const { meanwhile: others } = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx());
  assert.deepEqual(others.map(({ data, sameMoney }) => [data.Amount, sameMoney]), [[300, true], [50, false]]);
});

test('Somebody who is first again between the look and the press only makes one look again', async () => {
  const { ann, ben, pay, paid } = await withSupplier();
  await meanwhile(ann, () => pay(ann, 300), () => pay(ben, 200));
  const seen = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx());
  await pay(ben, 100);
  assert.equal(await sendAgainAs(ann.store, seen), 'refused');
  assert.equal((await paid()).length, 2);
  await assert.rejects(sendAgainAs(ann.store, seen), /no longer in the queue/);
  assert.equal(await sendAgainAs(ann.store, await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx())), 'saved');
  assert.deepEqual((await paid()).map(({ data }) => data.Amount).sort((a, b) => a - b), [100, 200, 300]);
});

test('An answer that was lost is not a refusal: that entry cannot be entered again, and is saved once', async () => {
  const { ann, ben, pay, paid } = await withSupplier();
  await meanwhile(ann, () => pay(ann, 300), () => pay(ben, 200));
  const seen = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx());
  ann.cut = true;
  assert.equal(await sendAgainAs(ann.store, seen), 'waits');
  assert.equal((await paid()).length, 2);
  const [item] = ann.store.queue();
  assert.deepEqual([item.status, item.tried, refusedOn(ann)], ['waiting', true, undefined]);
  await assert.rejects(workOutAgain(ann.store, item.key, ann.ctx()), /changed meanwhile/);
  await assert.rejects(sendAgainAs(ann.store, { ...seen, key: item.key }), /has not refused/);
  ann.up = true;
  await ann.store.sync();
  assert.deepEqual([ann.store.queue().length, (await paid()).length], [0, 2]);
});

test('Without internet nobody can see what changed, so nothing is worked out', async () => {
  const { ann, ben, pay } = await withSupplier();
  await meanwhile(ann, () => pay(ann, 300), () => pay(ben, 200));
  ann.up = false;
  await assert.rejects(workOutAgain(ann.store, refusedOn(ann).key, ann.ctx()), /needs the internet/);
  assert.equal(ann.store.queue()[0].status, 'conflict');
});

test('What was made for it on the same device is sent after it', async () => {
  const { ann, ben, pay, paid } = await withSupplier();
  await meanwhile(ann, async () => { const { id: payment } = await pay(ann, 300); await ann.does(stock.voidSupplierPayment, { payment, reason: 'Wrong supplier' }); }, () => pay(ben, 200));
  assert.deepEqual(ann.store.queue().map(({ status }) => status), ['conflict', 'blocked']);
  assert.equal(await sendAgainAs(ann.store, await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx())), 'saved');
  assert.equal(ann.store.queue().length, 0);
  assert.deepEqual((await paid()).map(({ data, state }) => [data.Amount, state]).sort(), [[200, 'Posted'], [300, 'Voided']]);
});

test('The owner enters again what another person left on the device', async () => {
  const at = await withSupplier();
  const cara = await at.device(at.cara);
  await meanwhile(cara, () => at.pay(cara, 300), () => at.pay(at.ben, 200));
  assert.ok(refusedOn(cara));
  cara.store.close();
  const owner = await at.device(at.owner, cara.persistence);
  assert.equal(await sendAgainAs(owner.store, await workOutAgain(owner.store, refusedOn(owner).key, owner.ctx())), 'saved');
  assert.deepEqual((await at.paid()).map(({ data }) => data.Amount).sort(), [200, 300]);
});

test('A payment of a client shows which billing it pays now', async () => {
  const at = await business();
  const project = (await at.first(site.createProject, { name: 'Two-storey house' })).id;
  const { id: estimate, items } = await at.first(site.createEstimate, { project, vatRate: 0.12, items: [{ itemNo: '1', division: 'Works', description: 'Walls', unit: 'lot', qty: 1, material: 100000 }] });
  await at.first(site.sendEstimate, { estimate });
  await at.first(site.acceptEstimate, { estimate, retentionRate: 0, advanceRate: 0 });
  for (const percent of [10, 30]) await at.first(site.billProgress, { project, percents: [{ item: items[0], percent }] });
  const [ann, ben] = [await at.device(at.ann), await at.device(at.ben)];
  const collect = (device, amount) => device.does(site.collect, { project, amount, withheld: 100, method: 'Cheque', reference: `C-${amount}`, description: 'Second payment', date: DAY });
  const { id: mine } = await meanwhile(ann, () => collect(ann, 5000), () => collect(ben, 11000));
  const again = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx());
  const [one, two] = (await at.onServer('projectEntry', { Project: project, Kind: 'Progress' })).sort((a, b) => a.data.Seq - b.data.Seq).map(({ data }) => data.Number);
  assert.deepEqual([again.pays, again.amounts], [[one, two], [22500, 17400]]);
  assert.equal(await sendAgainAs(ann.store, again), 'saved');
  const saved = (await at.onServer('projectEntry', { Project: project, Kind: 'Collection' })).find((entry) => entry.id === mine).data;
  assert.deepEqual([saved.Collected, saved.Withheld, saved.MethodKind, saved.Reference, saved.Description, saved.BusinessDate], [5000, 100, 'Cheque', 'C-5000', 'Second payment', DAY]);

  await meanwhile(ann, () => ann.does(site.billProgress, { project, percents: [{ item: items[0], percent: 40 }] }), () => collect(ben, 100));
  assert.deepEqual(ann.store.queue().map(({ status, message }) => [status, /at the same moment/.test(message)]), [['conflict', true]]);
  assert.equal(refusedOn(ann), undefined, 'a billing is worked out from all that came before it');
});

test('At the till, what a customer pays on a sale or a layaway is entered again, and a sale on account is not', async () => {
  const at = await business();
  const item = (await at.first(stock.addItem, { code: 'A', name: 'Rice', unit: 'sack', price: 100, cost: 50, opening: { location: at.shop.store, qty: 50 } })).id;
  const customer = id();
  at.server.store.user = at.ben;
  await at.server.store.batch([{ op: 'create', contentType: 'customer', id: customer, data: { FirstName: 'Nena', LastName: 'Santos', CreditLimit: 50000 } }], { key: id() });
  const [ann, ben] = [await at.device(at.ann), await at.device(at.ben)];
  const shift = (await ann.does(till.openShift, { drawer: 'Front', cashier: at.shop.staff.Cashier, openingCash: 0 })).id;
  const [cash, credit] = [at.shop.methods.Cash, at.shop.methods.OnCredit];
  const { id: sale } = await ann.does(till.sell, { customer, lines: [{ item, qty: 10 }], payments: [{ method: credit }] }, { shift });
  const { id: layaway } = await ann.does(till.startLayaway, { customer, lines: [{ item, qty: 5 }], deposit: { method: cash, amount: 100 } }, { shift });
  for (const type of ['sale', 'payment', 'shift', 'saleLine', 'stockLevel', 'turn']) await ben.store.list(type, { limit: 1000 });

  const once = async (command, input, more, amounts) => {
    await meanwhile(ann, () => ann.does(command, { ...input, method: cash, amount: 200, tendered: 500, note: 'By her son' }, { shift }), () => ben.does(command, { ...input, method: cash, amount: 50 }, { shift }));
    assert.ok(refusedOn(ann), JSON.stringify(ann.store.queue().map(({ status, message }) => [status, message])));
    const again = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx());
    assert.deepEqual(again.amounts, amounts);
    assert.equal(await sendAgainAs(ann.store, again), 'saved');
    const paid = (await at.onServer('payment', { Sale: input.sale })).filter(({ data }) => data.Amount === 200);
    assert.deepEqual(paid.map(({ data }) => [data.Tendered, data.Change, data.Note, data.Shift]), [[500, 300, 'By her son', shift]]);
  };
  await once(till.collect, { sale }, {}, [950, 750]);
  await once(till.addLayawayDeposit, { sale: layaway }, {}, [350, 150]);

  const onAccount = (device) => device.does(till.sell, { customer, lines: [{ item, qty: 1 }], payments: [{ method: credit }] }, { shift });
  await meanwhile(ann, () => onAccount(ann), () => onAccount(ben));
  assert.deepEqual(ann.store.queue().map(({ status }) => status), ['conflict']);
  assert.match(ann.store.queue()[0].message, /OneAtATimeOnAccount/);
  assert.equal(refusedOn(ann), undefined);
});

test('At the desk, a payment and a deposit of a guest are entered again on the bill as it is now', async () => {
  const at = await business();
  const [type, room, rate] = [id(), id(), id()];
  await at.server.store.batch([['roomType', type, { Name: 'Standard', Use: 'Guest', Capacity: 2 }], ['room', room, { Code: '101', RoomType: type }], ['roomRate', rate, { RoomType: type, Name: 'Normal', RoomOnly: 1000, DefaultFor: type }]]
    .map(([contentType, one, data]) => ({ op: 'create', contentType, id: one, data })), { key: id() });
  const [ann, ben] = [await at.device(at.ann), await at.device(at.ben)];
  const shift = (await ann.does(desk.openShift, { drawer: 'Desk', cashier: at.shop.staff.Cashier, openingCash: 0 })).id;
  const { booking } = await ann.does(desk.book, { customer: { LastName: 'Cruz' }, arrival: DAY, departure: '2026-07-08', rooms: [{ room, rate }], adults: 1, source: 'WalkIn', checkInNow: true }, { shift });
  for (const type of Object.keys(suite.contentTypes)) await ben.store.list(type, { limit: 1000 });
  const cash = at.shop.methods.Cash;
  const customer = (await ann.store.get(booking)).data.Customer;
  at.server.store.user = at.ben;
  await at.server.store.update(customer, { ...(await at.server.store.get(customer)).data, CreditLimit: 50000 });
  for (const device of [ann, ben]) await device.store.list('customer');
  const both = async (command, amounts, method = cash) => {
    await meanwhile(ann, () => ann.does(command, { booking, customer, method, amount: 300, note: 'At the door' }, { shift }), () => ben.does(command, { booking, customer, method, amount: 100 }, { shift }));
    assert.ok(refusedOn(ann), JSON.stringify(ann.store.queue().map(({ status, message }) => [status, message])));
    const again = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx());
    assert.deepEqual(again.amounts, amounts);
    assert.equal(await sendAgainAs(ann.store, again), 'saved');
  };
  await both(desk.takeDeposit, [100, 400]);
  await both(desk.useDeposit, [1900, 1600]);
  await both(desk.takePayment, [1500, 1200]);
  await both(desk.takePayment, [1100, 800], at.shop.methods.OnCredit);
  await both(desk.collectAccount, [300, 0]);
  const saved = await at.onServer('payment', { Booking: booking });
  const kinds = ['Deposit', 'DepositUse', 'OnAccount', 'Payment', 'Payment'];
  assert.deepEqual(saved.map(({ data }) => `${data.Kind} ${data.Amount} ${data.Note ?? ''}`.trim()).sort(), kinds.flatMap((kind) => [`${kind} 100`, `${kind} 300 At the door`]).sort());
});

test('When its shift was closed after the refusal it says so, and goes through an open shift first', async () => {
  const at = await withSupplier();
  const { ann, ben } = at;
  const shift = (await ann.does(till.openShift, { drawer: 'Front', cashier: at.shop.staff.Cashier, openingCash: 1000 })).id;
  await ben.store.list('shift');
  const cash = { method: at.shop.methods.Cash, fromDrawer: true, chequeNumber: undefined, reference: undefined };
  await meanwhile(ann, () => ann.does(stock.paySupplier, { supplier: at.supplier, amount: 300, ...cash }, { shift }), () => at.pay(ben, 200));
  const { key } = refusedOn(ann);
  await ben.does(till.closeShift, { shift, counted: { cash: 1000 }, note: 'Counted' }, { shift });
  await assert.rejects(workOutAgain(ann.store, key, ann.ctx()), /The shift it was made in is closed\. Press "Send again" once/);

  await ann.store.retry(key);
  const [item] = ann.store.queue();
  assert.equal(closedShiftOf(item), shift);
  const next = (await ann.does(till.openShift, { drawer: 'Front', cashier: at.shop.staff.Cashier, openingCash: 1000 })).id;
  await moveToShift(ann.store, { from: shift, to: next, reason: '' });
  const again = await workOutAgain(ann.store, refusedOn(ann).key, ann.ctx({ shift: next }));
  assert.deepEqual(again.amounts, [800, 500]);
  assert.equal(await sendAgainAs(ann.store, again), 'saved');
  const { Shift, Amount, Note } = (await at.paid()).find(({ data }) => data.Amount === 300).data;
  assert.deepEqual([Shift, Amount], [next, 300]);
  assert.match(Note, /^Entered by ann on .* without internet\./);
});

test('The store tells how far the clock of the device is ahead, for commands that depend on the day', () => {
  const api = { clockAhead: 90_000 };
  const store = new OfflineStore(api, { packageDocument: suite });
  assert.equal(store.clockAhead, 90_000);
  delete api.clockAhead;
  assert.equal(store.clockAhead, null);
  store.close();
});

test('Entries that were refused for another reason are not offered', () => {
  const definitionOf = (type) => suite.contentTypes[type];
  const steps = [{ op: 'create', contentType: 'supplierPayment', id: id(), data: { Supplier: id(), Amount: 5 } }];
  const place = "The rule 'OnePlaceInTheAccount' on 'supplierPayment' allows one entry per value, and another entry already holds this one.";
  const offered = (more) => canEnterAgain({ status: 'conflict', message: place, steps, ...more }, definitionOf);
  assert.equal(offered({}), true);
  for (const more of [
    { message: 'This shift is closed. Open a shift first.' }, { message: null }, { status: 'waiting' }, { status: 'blocked' }, { status: 'other', steps: [] },
    { steps: [...steps, { op: 'create', contentType: 'auditNote', id: id(), data: {} }] }, { steps: [{ ...steps[0], data: { ...steps[0].data, Approval: id() } }] },
    { message: "The rule 'OneSupplierInvoice' on 'receipt' allows one entry per value, and another entry already holds this one." },
  ]) assert.equal(offered(more), false, JSON.stringify(more));
});
