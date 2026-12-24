// What the server refuses a cashier who does not use the till but sends her own requests. Skipped unless an empty server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_PASSWORD=<of admin> node --test tests/pos-guards-server.test.mjs
// The server needs the settings in package/dist/self-transitions.example.txt. The test installs the shop and makes the staff; it can run again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { run } from '../web/engine/run.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { setUpBusiness } from '../tools/setup-business.mjs';
import { packageDocument } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 300000 };
const STAFF_PASSWORD = 'Guard-Test-2026-xyz!';
const STAFF = 'Name,Position,SignIn\nLiza Ramos,Owner,liza\nNoel Baguio,Supervisor,noel\nJun Abella,Cashier,jun\nMia Cruz,Cashier,mia\nDan Lim,Front desk,dan\n';
const id = () => crypto.randomUUID();
const now = () => new Date().toISOString();
const DAY = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);
const dayBack = (days) => new Date(Date.parse(`${DAY}T00:00:00Z`) - days * 86400e3).toISOString().slice(0, 10);

async function call(method, path, body, token) {
  const response = await fetch(SUITE_SERVER + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: `Bearer ${token}` }) }, body: body && JSON.stringify(body) });
  const text = await response.text();
  return { status: response.status, body: text ? JSON.parse(text) : null };
}

/** Somebody with a token and nothing else: every request is written by hand. */
async function signIn(name) {
  const { body } = await call('POST', '/api/auth/login', { username: `${name}@staff.invalid`, password: STAFF_PASSWORD });
  assert.ok(body.token, `${name} cannot sign in`);
  const send = async (steps) => {
    const answer = await call('POST', '/api/contents/batch', { steps }, body.token);
    return { ok: answer.status === 200, status: answer.status, why: (answer.body?.errors ?? []).map((error) => error.reason).join(' ') || answer.body?.detail || '' };
  };
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('shop') });
  await store.login(`${name}@staff.invalid`, STAFF_PASSWORD);
  return {
    send, store, token: body.token,
    create: async (contentType, data, own = id()) => ({ id: own, ...await send([{ op: 'create', contentType, id: own, data }]) }),
    move: (entry, transition, data) => send([{ op: 'transition', id: entry, transition, data }]),
    get: async (entry) => (await call('GET', `/api/contents/${entry}`, null, body.token)).body,
    put: async (entry, data) => (await call('PUT', `/api/contents/${entry}`, { data }, body.token)).status,
  };
}

let ready;
const start = () => (ready ??= prepare());
async function prepare() {
  const document = packageDocument('shop');
  await setUpBusiness({
    server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Shop' }, staff: STAFF, passwords: () => ({ for: () => STAFF_PASSWORD }),
  }, (what, text) => assert.notEqual(what, 'differs', text));
  const admin = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: document });
  await admin.login(SUITE_USER, SUITE_PASSWORD);
  const [cashier, other, supervisor, owner, desk] = await Promise.all(['jun', 'mia', 'noel', 'liza', 'dan'].map(signIn));
  const staff = Object.fromEntries((await admin.list('staff')).map((entry) => [entry.data.Name.split(' ')[0].toLowerCase(), entry.id]));
  const methods = Object.fromEntries((await admin.list('payMethod')).map((entry) => [entry.data.Kind, entry.id]));
  const place = (await admin.list('location'))[0].id;
  const [tax] = await admin.list('taxSetting');
  const steps = [];
  const goods = (data) => { steps.push({ op: 'create', contentType: 'item', id: id(), data: { Code: `G-${id().slice(0, 8)}`, Unit: 'piece', Kind: 'Service', TrackStock: false, ...data } }); return steps.at(-1).id; };
  const items = { service: goods({ Name: 'Repair', Price: 1120 }), medicine: goods({ Name: 'Cough syrup', Price: 112, DiscountEligible: true }), basic: goods({ Name: 'Soap', Price: 100 }) };
  steps.push({ op: 'create', contentType: 'itemTerms', id: id(), data: { Item: items.basic, Vat: 'Vatable', BasicGoods: true } });
  await admin.batch(steps, { key: id() });
  const shop = { admin, cashier, other, supervisor, owner, desk, staff, methods, place, tax, items };
  shop.shift = await openDrawer(shop);
  return shop;
}

const shiftData = (staff, more = {}) => ({ Cashier: staff, Drawer: `T-${id().slice(0, 8)}`, BusinessDate: DAY, OpenedAt: now(), OpeningCash: 0, ...more });
async function openDrawer({ cashier, staff }) {
  const made = await cashier.create('shift', shiftData(staff.jun));
  assert.equal(made.why, '');
  return made.id;
}

const accepted = (answer) => assert.equal(answer.why || answer.status, 200, answer.why);
const refused = (answer, text) => { assert.equal(answer.ok, false, 'the server accepted it'); assert.match(answer.why, text); };

const saleData = (shop, key, more = {}) => ({ Key: key, Kind: 'Sale', BusinessDate: DAY, OpenedAt: now(), Cashier: shop.staff.jun, Shift: shop.shift, Location: shop.place, ...more });
async function newSale(shop, more = {}) {
  const key = id();
  accepted(await shop.cashier.create('sale', saleData(shop, key, more), key));
  return key;
}
const lineData = (shop, sale, more = {}) => ({
  Sale: sale, LineNo: 1, Item: shop.items.service, Description: 'Repair', Qty: 1, Unit: 'piece', Factor: 1, UnitPrice: 1120, ListPrice: 1120, VatRate: 0.12, VatClass: 'Vatable', PriceIncludesVat: true, BusinessDate: DAY, ...more,
});
const payData = (shop, more = {}) => ({ Kind: 'Payment', Method: shop.methods.Cash, MethodKind: 'Cash', Amount: 1120, Shift: shop.shift, BusinessDate: DAY, PaidAt: now(), Seq: 1, ...more });
const approvalData = (shop, more = {}) => ({ Action: 'Refund', Amount: 1120, RequestedBy: shop.staff.jun, ApprovedBy: shop.staff.noel, Reason: 'Broken', BusinessDate: DAY, ...more });
async function approved(shop, more) {
  const made = await shop.supervisor.create('approval', approvalData(shop, more));
  accepted(made);
  return made.id;
}

/** A finished sale of one repair for 1,120. */
async function sold(shop) {
  const sale = await newSale(shop);
  const line = await shop.cashier.create('saleLine', lineData(shop, sale));
  accepted(line);
  const payment = await shop.cashier.create('payment', payData(shop, { Sale: sale }));
  accepted(payment);
  accepted(await shop.cashier.move(sale, 'Complete', { Total: 1120, CompletedAt: now(), Tenders: 1, Shift: shop.shift, Cashier: shop.staff.jun, BusinessDate: DAY }));
  return { sale, line: line.id, payment: payment.id };
}

test('Only the owner or a supervisor gives an approval, and only in their own name', live, async () => {
  const shop = await start();
  refused(await shop.cashier.create('approval', approvalData(shop, { Subject: id() })), /Forbidden|forbidden|^$/);
  refused(await shop.supervisor.create('approval', approvalData(shop, { Subject: id(), ApprovedBy: shop.staff.liza })), /your own sign-in/);
  const mine = await approved(shop, { Subject: id() });
  assert.equal(await shop.supervisor.put(mine, approvalData(shop, { Subject: id(), Amount: 9000 })), 403);
  assert.ok((await call('DELETE', `/api/contents/${mine}`, null, shop.supervisor.token)).status >= 400);
  assert.equal((await shop.supervisor.get(mine)).data.Amount, 1120);
});

test('An owner who is signed in approves in the same batch as the entry', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  const approval = id();
  const steps = [
    { op: 'create', contentType: 'approval', id: approval, data: approvalData(shop, { Action: 'Discount', Subject: sale, Amount: 120, ApprovedBy: shop.staff.liza }) },
    { op: 'create', contentType: 'saleLine', id: id(), data: lineData(shop, sale, { UnitPrice: 1000, PriceReason: 'Regular customer', Approval: approval, ApprovedBy: shop.staff.liza }) },
  ];
  accepted(await shop.owner.send(steps));
  assert.equal((await shop.owner.send(steps.map((step) => ({ ...step, id: id() })))).ok, false, 'the approval was used beyond its amount');
});

test('A cashier cannot give money back by naming a supervisor', live, async () => {
  const shop = await start();
  const { sale, line, payment } = await sold(shop);
  const back = { Kind: 'Return', ReturnOf: sale, Reason: 'Broken' };
  const naming = id();
  refused(await shop.cashier.create('sale', saleData(shop, naming, { ...back, ApprovedBy: shop.staff.noel }), naming), /approval/);
  const other = id();
  refused(await shop.cashier.create('sale', saleData(shop, other, { ...back, Approval: await approved(shop, { Action: 'Return', Subject: id() }) }), other), /approval/);

  const id1 = await newSale(shop, { ...back, Approval: await approved(shop, { Action: 'Return', Subject: sale }) });
  const taken = { ReturnOf: line, Qty: -1, VatBack: -120, ExemptBack: 0 };
  refused(await shop.cashier.create('saleLine', lineData(shop, id1, { ...taken, UnitPrice: 9000, ListPrice: undefined })), /Only 1120(\.0+)? was paid/);
  accepted(await shop.cashier.create('saleLine', lineData(shop, id1, { ...taken, ListPrice: undefined })));
  refused(await shop.cashier.create('saleLine', lineData(shop, id1, { ...taken, ListPrice: undefined })), /can still be returned|was paid/);

  const refund = payData(shop, { Kind: 'Refund', Sale: id1, RefundOf: payment });
  refused(await shop.cashier.create('payment', { ...refund, ApprovedBy: shop.staff.noel }), /approval/);
  refused(await shop.cashier.create('payment', { ...refund, Approval: await approved(shop, { Subject: id1, Amount: 100 }) }), /approval/);
  refused(await shop.cashier.create('payment', { ...refund, Kind: 'Payment' }), /only gives money back/);
  const Approval = await approved(shop, { Subject: id1 });
  const paid = await shop.cashier.create('payment', { ...refund, Amount: 1000, Approval });
  accepted(paid);
  assert.equal((await shop.cashier.get(paid.id)).data.ApprovedBy, shop.staff.noel);
  refused(await shop.cashier.create('payment', { ...refund, Amount: 100, Seq: 2, Approval }), /./);
});

test('A deposit is given back once, with an approval, and never as a refund', live, async () => {
  const shop = await start();
  const customer = id();
  accepted(await shop.cashier.create('customer', { LastName: 'Digal' }, customer));
  const sale = await newSale(shop, { Kind: 'Layaway', Customer: customer });
  const deposit = await shop.cashier.create('payment', payData(shop, { Kind: 'Deposit', Sale: sale, Amount: 500 }));
  accepted(deposit);
  const back = payData(shop, { Kind: 'DepositReturn', Sale: sale, RefundOf: deposit.id, Amount: 500, Seq: 2 });
  refused(await shop.cashier.create('payment', back), /approval/);
  refused(await shop.cashier.create('payment', { ...back, Kind: 'Refund', Approval: await approved(shop, { Subject: sale }) }), /belongs to the return/);
  accepted(await shop.cashier.create('payment', { ...back, Approval: await approved(shop, { Action: 'DepositReturn', Subject: sale }) }));
  refused(await shop.cashier.create('payment', { ...back, Seq: 3, Approval: await approved(shop, { Action: 'DepositReturn', Subject: sale }) }), /still be given back|deposit is left/);
});

test('Any discount the law does not set needs an approval', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  const line = (more) => shop.cashier.create('saleLine', lineData(shop, sale, { PriceReason: 'Promo', ...more }));
  refused(await line({ DiscountKind: 'Promo', PercentOff: 100 }), /approval/);
  refused(await line({ PercentOff: 5 }), /approval/);
  refused(await line({ DiscountKind: 'Manual', AmountOff: 50 }), /approval/);
  refused(await line({ UnitPrice: 1, ApprovedBy: shop.staff.noel }), /approval/);
  refused(await line({ DiscountKind: 'Senior', DiscountIds: 'X', DiscountRate: 0.2, Entitled: 1, People: 1, RemovesVat: true }), /law/);
  refused(await line({ DiscountKind: 'None', DiscountRate: 1, Entitled: 1, People: 1 }), /law/);
  refused(await line({ DiscountKind: 'Senior', DiscountIds: 'X', BasicCovered: 100000, AmountOff: 1000 }), /./);
  const medicine = { Item: shop.items.medicine, Description: 'Cough syrup', UnitPrice: 112, ListPrice: 112, DiscountKind: 'Senior', DiscountIds: 'OSCA-1', Entitled: 1, People: 1, RemovesVat: true };
  refused(await line({ ...medicine, DiscountRate: 0.9 }), /law/);
  accepted(await line({ ...medicine, DiscountRate: 0.2 }));
  const Approval = await approved(shop, { Action: 'Discount', Subject: sale, Amount: 100 });
  refused(await line({ DiscountKind: 'Promo', PercentOff: 10, Approval, ApprovedBy: shop.staff.noel }), /at least this amount/);
  refused(await line({ DiscountKind: 'Promo', PercentOff: 5, Approval, ApprovedBy: shop.staff.liza }), /approval/);
  accepted(await line({ DiscountKind: 'Promo', PercentOff: 5, Approval, ApprovedBy: shop.staff.noel }));
  refused(await line({ DiscountKind: 'Promo', PercentOff: 5, Approval, ApprovedBy: shop.staff.noel }), /at least this amount/);
});

test('Price and VAT are those of the item and the tax settings', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  const line = (more) => shop.cashier.create('saleLine', lineData(shop, sale, more));
  refused(await line({ UnitPrice: 1, ListPrice: undefined }), /price list/);
  refused(await line({ UnitPrice: 1, ListPrice: 1 }), /price list/);
  refused(await line({ Factor: 0.01 }), /not sold by/);
  refused(await line({ VatRate: 0 }), /VAT/);
  refused(await line({ VatRate: 0.05 }), /VAT/);
  refused(await line({ VatRate: 0, VatClass: 'Exempt' }), /VAT/);
  refused(await line({ PriceIncludesVat: false }), /VAT/);
  const promised = id();
  const Promised = [{ Item: shop.items.service, Unit: 'piece', Price: 1, As: `${shop.items.service}|piece|1` }];
  refused(await shop.cashier.create('sale', saleData(shop, promised, { Promised }), promised), /promised/);
  accepted(await line({}));
});

test('Goods kept in stock are not sold without taking them out of stock', live, async () => {
  const shop = await start();
  const item = id();
  await shop.admin.batch([{ op: 'create', contentType: 'item', id: item, data: { Code: `S-${id().slice(0, 8)}`, Name: 'Lamp', Unit: 'piece', Price: 100, Kind: 'Goods', TrackStock: true } }], { key: id() });
  const sale = await newSale(shop);
  refused(await shop.cashier.create('saleLine', lineData(shop, sale, { Item: item, Description: 'Lamp', UnitPrice: 100, ListPrice: 100 })), /out of stock/);
});

test('A shift is opened for oneself and for today, and money keeps its day and its way to pay', live, async () => {
  const shop = await start();
  refused(await shop.cashier.create('shift', shiftData(shop.staff.mia)), /person who works in it/);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun, { BusinessDate: dayBack(30) })), /for today/);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun, { BusinessDate: dayBack(-30) })), /for today/);
  const sale = await newSale(shop);
  refused(await shop.cashier.create('payment', payData(shop, { Sale: sale, BusinessDate: dayBack(1) })), /day of its shift/);
  refused(await shop.cashier.create('payment', payData(shop, { Sale: sale, MethodKind: 'Card' })), /way to pay/);
  refused(await shop.cashier.create('payment', payData(shop, { Sale: sale, MethodKind: 'Card', Method: undefined })), /way to pay/);
  const own = id();
  refused(await shop.cashier.create('sale', saleData(shop, own, { BusinessDate: dayBack(1) }), own), /day of its shift/);
});

test('A shift is closed by its cashier with the cash that the server adds up', live, async () => {
  const base = await start();
  const shop = { ...base, shift: await openDrawer(base) };
  await sold(shop);
  const close = (more) => ({ Key: shop.shift, ClosedAt: now(), CountedCash: 1000, ExpectedCash: 1120, OverShort: -120, Report: { a: 1 }, ...more });
  refused(await shop.other.move(shop.shift, 'Close', close()), /own cashier/);
  refused(await shop.cashier.move(shop.shift, 'Close', close({ ExpectedCash: 1000, OverShort: 0 })), /should hold 1120/);
  refused(await shop.cashier.move(shop.shift, 'Close', close({ OverShort: 0 })), /Over or short/);
  refused(await shop.cashier.move(shop.shift, 'Close', close({ Key: base.shift })), /own id/);
  accepted(await shop.cashier.move(shop.shift, 'Close', close()));
});

test('A supervisor and nobody lower sets a credit limit', live, async () => {
  const shop = await start();
  const customer = id();
  refused(await shop.cashier.create('customer', { LastName: 'Digal', CreditLimit: 50000 }), /credit limit/);
  accepted(await shop.desk.create('customer', { LastName: 'Digal' }, customer));
  assert.equal(await shop.desk.put(customer, { LastName: 'Digal', CreditLimit: 50000 }), 422);
  assert.equal(await shop.supervisor.put(customer, { LastName: 'Digal', CreditLimit: 5000 }), 200);
  assert.equal(await shop.desk.put(customer, { LastName: 'Digal', Phone: '0917', CreditLimit: 5000 }), 200);
  assert.equal(await shop.desk.put(customer, { LastName: 'Digal', Phone: '0917' }), 422);
});

test('A cashier does not receive the ID number and birth date of a customer', live, async () => {
  const shop = await start();
  const customer = id();
  accepted(await shop.desk.create('customer', { LastName: 'Digal', IdNumber: 'P-123', BirthDate: '1980-02-03' }, customer));
  const { data } = await shop.cashier.get(customer);
  assert.deepEqual(data, { LastName: 'Digal' });
  assert.equal((await shop.desk.get(customer)).data.IdNumber, 'P-123');
});

test('A note in the log is in the name of its writer, and names an approver only with the approval', live, async () => {
  const shop = await start();
  const note = { At: now(), Action: 'Approved', Subject: 'Sale' };
  refused(await shop.cashier.create('auditNote', { ...note, Staff: shop.staff.liza }), /own name/);
  refused(await shop.cashier.create('auditNote', { ...note, Staff: shop.staff.jun, ApprovedBy: shop.staff.liza }), /approval/);
  accepted(await shop.cashier.create('auditNote', { ...note, Staff: shop.staff.jun, ApprovedBy: shop.staff.noel, Approval: await approved(shop, { Subject: id() }) }));
});

test('Amounts nobody means are refused', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  assert.equal((await shop.cashier.create('payment', payData(shop, { Sale: sale, Amount: 99999999999 }))).status, 400);
  assert.equal((await shop.cashier.create('saleLine', lineData(shop, sale, { Qty: 1e9 }))).status, 400);
});

test('The till itself sells, takes a deposit, returns in parts and closes within these rules', live, async () => {
  const base = await start();
  const shift = await openDrawer(base);
  const as = async (who, command, input) => (await run(who.store, command, input, { now: new Date(), businessDate: DAY, user: { ...who.store.user }, shift, settings: {}, id })).result;
  const lamp = (await as(base.owner, stock.addItem, { code: `L-${id().slice(0, 8)}`, name: 'Lamp', unit: 'piece', price: 99.99, cost: 60, kind: 'Goods', vat: 'Vatable', opening: { location: base.place, qty: 10 } })).id;
  const cash = { method: base.methods.Cash };
  const noel = { approvedBy: base.staff.noel, reason: 'Broken' };
  const sale = await as(base.cashier, withApproval(till.sell, base.supervisor.store), { lines: [{ item: lamp, qty: 3 }], payments: [cash], ...noel, discount: { kind: 'Promo', percentOff: 7, reason: 'Fiesta' } });
  const [line] = await base.cashier.store.list('saleLine', { where: { Sale: sale.id } });
  for (let piece = 0; piece < 3; piece++) {
    await as(base.cashier, withApproval(till.returnGoods, base.supervisor.store), { sale: sale.id, ...noel, lines: [{ line: line.id, qty: 1 }], refunds: [cash] });
  }
  const back = await base.cashier.store.list('saleLine', { where: { ReturnOf: line.id } });
  assert.equal(back.length, 3);
  for (const field of ['LineTotal', 'VatAmount', 'VatableSales', 'ExemptSales']) {
    const centavos = (row) => Math.round(row.data[field] * 100);
    assert.deepEqual([field, centavos(line) + back.reduce((sum, row) => sum + centavos(row), 0)], [field, 0]);
  }
  const customer = id();
  accepted(await base.cashier.create('customer', { LastName: 'Pacatang' }, customer));
  const promised = await as(base.cashier, till.startLayaway, { customer, lines: [{ item: lamp, qty: 1 }], deposit: { ...cash, amount: 50 } });
  const { data } = await base.owner.store.get(lamp);
  await base.owner.store.update(lamp, { ...data, Price: 120, Inactive: true });
  assert.equal((await as(base.cashier, till.releaseLayaway, { sale: promised.id, payments: [cash] })).total, 99.99);
  await base.owner.store.update(lamp, { ...data, Price: 120, Inactive: false });
  const layaway = await as(base.cashier, till.startLayaway, { customer, lines: [{ item: lamp, qty: 1 }], deposit: { ...cash, amount: 50 } });
  await as(base.cashier, withApproval(till.cancelLayaway, base.supervisor.store), { sale: layaway.id, ...noel, refunds: [cash] });
  const closed = await as(base.cashier, till.closeShift, { counted: { cash: 99.99 } });
  assert.equal(closed.overShort, 0);
});
