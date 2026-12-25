// What the server refuses a cashier who does not use the till but sends her own requests. Skipped unless an empty server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_PASSWORD=<of admin> node --test tests/pos-guards-server.test.mjs
// The server needs the settings in package/dist/self-transitions.example.txt. The test installs the shop and makes the staff; it can run again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { OfflineStore } from '../web/engine/offline-store.mjs';
import { run } from '../web/engine/run.mjs';
import * as stock from '../web/parts/inventory/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { shiftReport } from '../web/parts/pos/reports.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { saveTaxRates } from '../web/parts/shared/tax-rates.mjs';
import { inTurn, turnsOf } from '../web/parts/shared/turns.mjs';
import { setUpBusiness } from '../tools/setup-business.mjs';
import { packageDocument } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 300000 };
const STAFF_PASSWORD = 'Guard-Test-2026-xyz!';
const STAFF = 'Name,Position,SignIn\nLiza Ramos,Owner,liza\nNoel Baguio,Supervisor,noel\nJun Abella,Cashier,jun\nMia Cruz,Cashier,mia\nDan Lim,Front desk,dan\nTess Villar,Bookkeeper,tess\n';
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
  const get = async (entry) => (await call('GET', `/api/contents/${entry}`, null, body.token)).body;
  // What anybody can write by hand as well: the turns that money needs.
  const turns = async (contentType, { Shift, RefundOf, MethodKind, Customer }, steps) => {
    if (!['payment', 'supplierPayment'].includes(contentType)) return steps;
    return inTurn({ id }, { bills: [RefundOf && (await get(RefundOf)).data.Sale, MethodKind === 'OnCredit' && Customer], shifts: [Shift] }, steps);
  };
  return {
    send, store, token: body.token, get,
    create: async (contentType, data, own = id()) => ({ id: own, ...await send(await turns(contentType, data, [{ op: 'create', contentType, id: own, data }])) }),
    move: (entry, transition, data) => {
      const steps = [{ op: 'transition', id: entry, transition, data }];
      return send(transition === 'Close' ? inTurn({ id }, { shifts: [entry] }, steps) : steps);
    },
    put: async (entry, data) => (await call('PUT', `/api/contents/${entry}`, { data }, body.token)).status,
  };
}

let ready;
/** One person has one shift of a day open at a time, so a test that closed the drawer leaves it to the next one to open another. */
async function start() {
  const shop = await (ready ??= prepare());
  if ((await shop.owner.store.get(shop.shift)).state !== 'Open') await openDrawer(shop);
  return shop;
}
async function prepare() {
  const document = packageDocument('shop');
  await setUpBusiness({
    server: SUITE_SERVER, kind: 'shop', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Shop' }, staff: STAFF, passwords: () => ({ for: () => STAFF_PASSWORD }),
  }, (what, text) => assert.notEqual(what, 'differs', text));
  const admin = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: document });
  await admin.login(SUITE_USER, SUITE_PASSWORD);
  const [cashier, other, supervisor, owner, desk, keeper] = await Promise.all(['jun', 'mia', 'noel', 'liza', 'dan', 'tess'].map(signIn));
  const staff = Object.fromEntries((await admin.list('staff')).map((entry) => [entry.data.Name.split(' ')[0].toLowerCase(), entry.id]));
  const methods = Object.fromEntries((await admin.list('payMethod')).map((entry) => [entry.data.Kind, entry.id]));
  const place = (await admin.list('location'))[0].id;
  const tax = (await admin.list('taxSetting')).find((entry) => !entry.data.ReplacedOn);
  const steps = [];
  const goods = (data) => { steps.push({ op: 'create', contentType: 'item', id: id(), data: { Code: `G-${id().slice(0, 8)}`, Unit: 'piece', Kind: 'Service', TrackStock: false, ...data } }); return steps.at(-1).id; };
  const items = { service: goods({ Name: 'Repair', Price: 1120 }), medicine: goods({ Name: 'Cough syrup', Price: 112, DiscountEligible: true }), basic: goods({ Name: 'Soap', Price: 100 }) };
  steps.push({ op: 'create', contentType: 'itemTerms', id: id(), data: { Item: items.basic, Vat: 'Vatable', BasicGoods: true } });
  await admin.batch(steps, { key: id() });
  const shop = { admin, cashier, other, supervisor, owner, desk, keeper, staff, methods, place, tax, items };
  await openDrawer(shop);
  return shop;
}

const shiftData = (staff, more = {}) => ({ Cashier: staff, Drawer: `T-${id().slice(0, 8)}`, BusinessDate: DAY, OpenedAt: now(), OpeningCash: 0, ...more });
const at = (store, shift) => ({ now: new Date(), businessDate: DAY, user: { ...store.user }, shift, settings: {}, id });
async function closeDrawers({ owner, staff }) {
  for (const Cashier of [staff.jun, staff.mia]) {
    for (const { id: shift } of await owner.store.list('shift', { where: { Cashier }, state: 'Open' })) {
      const { expected } = await shiftReport(owner.store, { shift });
      await run(owner.store, till.closeShift, { shift, counted: { cash: Number(expected.cash) }, note: 'Next test' }, at(owner.store, shift));
    }
  }
}
/** Closes the drawer of the test before and opens another one for the cashier. */
async function openDrawer(shop, more) {
  await closeDrawers(shop);
  const made = await shop.cashier.create('shift', shiftData(shop.staff.jun, more));
  assert.equal(made.why, '');
  shop.shift = made.id;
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
  Sale: sale, LineNo: 1, Item: shop.items.service, Description: 'Repair', Qty: 1, Unit: 'piece', Factor: 1, UnitPrice: 1120, ListPrice: 1120, TaxSetting: shop.tax.id, VatRate: 0.12, VatClass: 'Vatable', PriceIncludesVat: true, BusinessDate: DAY, ...more,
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
  const sale = await newSale(shop, { Kind: 'Layaway', Customer: customer, Basket: { lines: [{ item: shop.items.medicine, qty: 1 }], total: 112 } });
  const deposit = await shop.cashier.create('payment', payData(shop, { Kind: 'Deposit', Sale: sale, Amount: 500 }));
  accepted(deposit);
  const back = payData(shop, { Kind: 'DepositReturn', Sale: sale, RefundOf: deposit.id, Amount: 500, Seq: 2 });
  refused(await shop.cashier.create('payment', back), /approval/);
  refused(await shop.cashier.create('payment', { ...back, Kind: 'Refund', Approval: await approved(shop, { Subject: sale }) }), /belongs to the return/);
  accepted(await shop.cashier.create('payment', { ...back, Approval: await approved(shop, { Action: 'DepositReturn', Subject: sale }) }));
  refused(await shop.cashier.create('payment', { ...back, Seq: 3, Approval: await approved(shop, { Action: 'DepositReturn', Subject: sale }) }), /still be given back|deposit is left/);
});

test('A layaway says what is put aside, so that nobody breaks the lists of the shop with an empty one', live, async () => {
  const shop = await start();
  const customer = id();
  accepted(await shop.cashier.create('customer', { LastName: 'Digal' }, customer));
  const layaway = (Basket, key = id()) => shop.cashier.create('sale', saleData(shop, key, { Kind: 'Layaway', Customer: customer, Basket }), key);
  refused(await layaway(undefined), /goods/);
  for (const basket of [{}, { lines: [], total: 0 }, { lines: 'x', total: 1 }, { lines: [{ qty: 1 }], total: 1 }, { lines: [{ item: shop.items.medicine, qty: 1 }] }]) refused(await layaway(basket), /./);
  accepted(await layaway({ lines: [{ item: shop.items.medicine, qty: 1 }], total: 112 }));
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
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun)), /OneOpenShiftPerPersonAndDay/);
  await closeDrawers(shop);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.mia)), /person who works in it/);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun, { BusinessDate: dayBack(30) })), /for today/);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun, { BusinessDate: dayBack(-30) })), /for today/);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun, { BusinessDate: dayBack(-1) })), /for today/);
  await openDrawer(shop);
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
  refused(await shop.cashier.move(shop.shift, 'Close', close({ Key: id() })), /own id/);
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

test('A shift of an earlier day is opened only with an approval for that shift and that day', live, async () => {
  const shop = await start();
  await closeDrawers(shop);
  const Key = id();
  const day = dayBack(3);
  const late = (more) => shop.cashier.create('shift', shiftData(shop.staff.jun, { Key, BusinessDate: day, ...more }), Key);
  refused(await late({}), /for today/);
  refused(await late({ Approval: await approved(shop, { Action: 'LateShift', Subject: id(), BusinessDate: day }) }), /approval/);
  refused(await late({ Approval: await approved(shop, { Action: 'LateShift', Subject: Key }) }), /approval/);
  refused(await late({ Approval: await approved(shop, { Action: 'Refund', Subject: Key, BusinessDate: day }) }), /approval/);
  const Approval = await approved(shop, { Action: 'LateShift', Subject: Key, BusinessDate: day });
  accepted(await late({ Approval }));
  assert.equal((await shop.cashier.get(Key)).data.BusinessDate, day);
  await closeDrawers(shop);
  const again = id();
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun, { Key: again, BusinessDate: day, Approval }), again), /not for this shift and its day/);
});

test('Money and the close of a shift take turns, also when the requests are written by hand', live, async () => {
  const base = await start();
  const shop = { ...base, shift: await openDrawer(base) };
  const sale = await newSale(shop);
  const pay = (more) => ({ op: 'create', contentType: 'payment', id: id(), data: payData(shop, { Sale: sale, ...more }) });
  const close = { op: 'transition', id: shop.shift, transition: 'Close', data: { Key: shop.shift, ClosedAt: now(), CountedCash: 0, ExpectedCash: 0, OverShort: 0, Report: { a: 1 } } };
  refused(await shop.cashier.send([pay()]), /Take a turn/);
  refused(await shop.cashier.send([close]), /Take a turn/);
  const turns = (steps) => inTurn({ id }, { shifts: [shop.shift] }, steps);
  const [paid, closed] = await Promise.all([shop.cashier.send(turns([pay()])), shop.cashier.send(turns([close]))]);
  assert.equal(Number(paid.ok) + Number(closed.ok), 1, `${paid.why} ${closed.why}`);
  refused(paid.ok ? closed : paid, /should hold 1120|closed/);
});

test('The program, which knows the types of every part, adds up and closes a drawer of this smaller package', live, async () => {
  const shop = await start();
  const shift = await openDrawer(shop, { OpeningCash: 300 });
  const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('full') });
  await store.login('jun@staff.invalid', STAFF_PASSWORD);
  assert.ok(store.definition('projectCost'));
  assert.equal(Number((await shiftReport(store, { shift })).expected.cash), 300);
  await run(store, till.closeShift, { shift, counted: { cash: 300 } }, { now: new Date(), businessDate: DAY, user: store.user, shift, settings: {}, id });
  assert.equal((await store.get(shift)).state, 'Closed');
});

test('A turn that was asked for and never taken holds up nobody, and nobody asks for one on the drawer of somebody else', live, async () => {
  const base = await start();
  const shop = { ...base, shift: await openDrawer(base) };
  const sale = await newSale(shop);
  accepted(await shop.cashier.send([{ op: 'create', contentType: 'saleLine', id: id(), data: lineData(shop, sale) }]));
  refused(await shop.other.create('turn', { Shift: shop.shift }), /drawer of somebody else/);
  const steps = [{ op: 'create', contentType: 'payment', id: id(), data: payData(shop, { Sale: sale }) }];
  const pay = () => shop.owner.store.batch(inTurn({ id }, { bills: [sale], shifts: [shop.shift] }, steps), { key: id() });
  accepted(await shop.cashier.create('turn', { Shift: shop.shift }));
  accepted(await shop.cashier.create('turn', { Bill: sale }));
  refused(await shop.owner.send(inTurn({ id }, { bills: [sale], shifts: [shop.shift] }, steps)), /OneTurnPer/);
  await pay();
  const turns = await shop.owner.store.list('turn', { where: { Shift: shop.shift } });
  assert.deepEqual(turns.map((turn) => turn.state).sort(), ['Done', 'Dropped']);
  refused(await shop.cashier.send([{ op: 'transition', id: turns.find((turn) => turn.state === 'Done').id, transition: 'Drop' }]), /Done|from/);
});

test('Two people who find the same turn left behind do not both save on what they read', live, async () => {
  const base = await start();
  const shop = { ...base, shift: await openDrawer(base) };
  const sale = await newSale(shop);
  accepted(await shop.cashier.send([{ op: 'create', contentType: 'saleLine', id: id(), data: lineData(shop, sale) }]));
  accepted(await shop.cashier.create('turn', { Bill: sale }));
  const seen = new Map([[sale, await turnsOf(shop.owner.store, sale)]]);
  const change = (store, Seq) => store.batch(inTurn({ id }, { bills: [sale], shifts: [shop.shift] }, [{ op: 'create', contentType: 'payment', id: id(), data: payData(shop, { Sale: sale, Seq }) }], seen), { key: id() });
  const both = await Promise.allSettled([change(shop.owner.store, 1), change(shop.supervisor.store, 2)]);
  assert.deepEqual(both.map((one) => one.status).sort(), ['fulfilled', 'rejected']);
  assert.match(both.find((one) => one.status === 'rejected').reason.message, /Somebody else changed this|another writer|not finished/);
});

/** Goods with stock, made by the owner through the program. */
async function stocked(shop, qty) {
  const ctx = { now: new Date(), businessDate: DAY, user: { ...shop.owner.store.user }, shift: shop.shift, settings: {}, id };
  const made = await run(shop.owner.store, stock.addItem, { code: `A-${id().slice(0, 8)}`, name: 'Fan', unit: 'piece', price: 100, cost: 60, kind: 'Goods', vat: 'Vatable', opening: { location: shop.place, qty } }, ctx);
  const [level] = await shop.owner.store.list('stockLevel', { where: { Item: made.result.id } });
  return { item: made.result.id, level: level.id };
}

test('Goods put aside for a layaway are not sold to somebody else', live, async () => {
  const shop = await start();
  const [settings] = await shop.admin.list('stockSetting');
  await shop.admin.update(settings.id, { ...settings.data, BelowZero: 'Refuse' });
  const { item, level } = await stocked(shop, 3);
  const customer = id();
  accepted(await shop.cashier.create('customer', { LastName: 'Pacatang' }, customer));
  const ctx = { now: new Date(), businessDate: DAY, user: { ...shop.cashier.store.user }, shift: shop.shift, settings: {}, id };
  await run(shop.cashier.store, till.startLayaway, { customer, lines: [{ item, qty: 2 }] }, ctx);
  const buy = async (qty) => {
    const [sale, line] = [await newSale(shop), id()];
    const data = lineData(shop, sale, { Item: item, Description: 'Fan', Qty: qty, UnitPrice: 100, ListPrice: 100, Location: shop.place, Level: level, StockQty: -qty });
    return shop.cashier.send([
      { op: 'transition', id: level, transition: 'Issue', data: { MoveQty: qty } }, { op: 'create', contentType: 'saleLine', id: line, data }, { op: 'transition', id: level, transition: 'Settle', data: { Line: line } },
    ]);
  };
  refused(await buy(2), /2(\.0+)? of Fan are put aside for a layaway/);
  const [kept] = await shop.cashier.store.list('reservation', { where: { Item: item } });
  refused(await shop.cashier.move(kept.id, 'Release'), /still open/);
  accepted(await buy(1));
  await shop.admin.update(settings.id, { ...settings.data });
});

const issue = (level, qty, line) => [{ op: 'transition', id: level, transition: 'Issue', data: { MoveQty: qty } }, ...line, { op: 'transition', id: level, transition: 'Settle', data: { Line: line[0].id } }];
const newLine = (data) => ({ op: 'create', contentType: 'saleLine', id: id(), data });

test('One stock movement serves one line of a sale', live, async () => {
  const shop = await start();
  const { item, level } = await stocked(shop, 5);
  const sale = await newSale(shop);
  const line = () => newLine(lineData(shop, sale, { Item: item, Description: 'Fan', UnitPrice: 100, ListPrice: 100, Location: shop.place, Level: level, StockQty: -1 }));
  refused(await shop.cashier.send(issue(level, 1, [line(), line()])), /./);
  accepted(await shop.cashier.send(issue(level, 1, [line()])));
  assert.equal((await shop.cashier.get(level)).data.Balance, 4);
});

/** Two fans that cost 60 each, sold and brought back by requests written by hand. */
async function fansSold(shop) {
  const { item, level } = await stocked(shop, 5);
  const ctx = { now: new Date(), businessDate: DAY, user: { ...shop.cashier.store.user }, shift: shop.shift, settings: {}, id };
  const { result } = await run(shop.cashier.store, till.sell, { lines: [{ item, qty: 2 }], payments: [{ method: shop.methods.Cash }] }, ctx);
  const [line] = await shop.cashier.store.list('saleLine', { where: { Sale: result.sale } });
  const back = await newSale(shop, { Kind: 'Return', ReturnOf: result.sale, Reason: 'Broken', Approval: await approved(shop, { Action: 'Return', Subject: result.sale }) });
  const bring = async (qty, value, more = {}) => {
    const data = lineData(shop, back, {
      ReturnOf: line.id, Item: item, Description: 'Fan', DiscountKind: 'None', Qty: -qty, UnitPrice: 100, ListPrice: undefined, VatBack: -10.71, ExemptBack: 0, TaxSetting: undefined, Location: shop.place, Level: level, StockQty: qty, ...more,
    });
    const step = newLine(data);
    return shop.cashier.send([{ op: 'transition', id: level, transition: 'Receive', data: { MoveQty: data.StockQty, GivenValue: value } }, step, { op: 'transition', id: level, transition: 'Settle', data: { Line: step.id } }]);
  };
  return { bring, level };
}

test('Goods brought back bring in no more stock, and no more value, than was taken out for them', live, async () => {
  const shop = await start();
  const { bring, level } = await fansSold(shop);
  refused(await bring(1, 5000), /took out|left the stock/);
  refused(await bring(1, 120), /took out|left the stock/);
  refused(await bring(1, 60, { StockQty: 50 }), /./);
  accepted(await bring(1, 60));
  // Two fans had 21.43 VAT in them, so the second one takes back the centavo that is left.
  const last = { VatBack: -10.72 };
  refused(await bring(1, 61, last), /took out|left the stock/);
  accepted(await bring(1, 60, last));
  const { Balance, Value } = (await shop.cashier.get(level)).data;
  assert.deepEqual([Balance, Value], [5, 300]);
});

test('Goods brought back keep the VAT they were sold with', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  const [exempt, taxed] = [id(), id()];
  const senior = { Item: shop.items.medicine, Description: 'Cough syrup', Qty: 4, UnitPrice: 112, ListPrice: 112, DiscountKind: 'Senior', DiscountRate: 0.2, RemovesVat: true, People: 1, Entitled: 1, DiscountIds: 'OSCA-1' };
  accepted(await shop.cashier.create('saleLine', lineData(shop, sale, senior), exempt));
  accepted(await shop.cashier.create('saleLine', lineData(shop, sale, { LineNo: 2, Qty: 4 }), taxed));
  accepted(await shop.cashier.create('payment', payData(shop, { Sale: sale, Amount: 4800 })));
  accepted(await shop.cashier.move(sale, 'Complete', { Total: 4800, CompletedAt: now(), Tenders: 1, Shift: shop.shift, Cashier: shop.staff.jun, BusinessDate: DAY }));
  const back = await newSale(shop, { Kind: 'Return', ReturnOf: sale, Reason: 'Broken', Approval: await approved(shop, { Action: 'Return', Subject: sale, Amount: 4800 }) });
  const ofExempt = (more) => shop.cashier.create('saleLine', lineData(shop, back, { ReturnOf: exempt, Item: shop.items.medicine, Description: 'Cough syrup', Qty: -1, UnitPrice: 80, ListPrice: undefined, TaxSetting: undefined, VatRate: 0, VatBack: 0, ExemptBack: -80, DiscountKind: 'Senior', DiscountIds: 'OSCA-1', ...more }));
  const ofTaxed = (more) => shop.cashier.create('saleLine', lineData(shop, back, { ReturnOf: taxed, Qty: -1, ListPrice: undefined, TaxSetting: undefined, VatBack: -120, ExemptBack: 0, ...more }));
  refused(await ofExempt({ ExemptBack: 0 }), /VAT they were sold with/);
  refused(await ofExempt({ VatRate: 0.12, ExemptBack: 0 }), /VAT they were sold with/);
  refused(await ofExempt({ VatClass: 'ZeroRated' }), /VAT they were sold with/);
  refused(await ofExempt({ RemovesVat: true }), /VAT they were sold with/);
  refused(await ofTaxed({ VatBack: -480 }), /VAT they were sold with/);
  refused(await ofTaxed({ VatBack: 0 }), /VAT they were sold with/);
  refused(await ofTaxed({ PriceIncludesVat: false }), /VAT they were sold with/);
  accepted(await ofExempt({}));
  accepted(await ofTaxed({}));
});

test('What a customer owes stays within the credit limit, also when two sales are sent at once', live, async () => {
  const shop = await start();
  const customer = id();
  accepted(await shop.supervisor.create('customer', { LastName: 'Digal', CreditLimit: 2000 }, customer));
  const onAccount = async (seq) => {
    const sale = await newSale(shop, { Customer: customer });
    accepted(await shop.cashier.create('saleLine', lineData(shop, sale)));
    const more = { Kind: 'OnAccount', Method: shop.methods.OnCredit, MethodKind: 'OnCredit', Sale: sale, Customer: customer };
    const steps = [
      { op: 'create', contentType: 'payment', id: id(), data: payData(shop, more) },
      { op: 'transition', id: sale, transition: 'Complete', data: { Total: 1120, CompletedAt: now(), Tenders: 1, Shift: shop.shift, Cashier: shop.staff.jun, BusinessDate: DAY, Customer: customer, CreditSeq: seq } },
    ];
    return { sale, steps, turns: (bills) => inTurn({ id }, { bills, shifts: [shop.shift] }, steps) };
  };
  const made = [await onAccount(1), await onAccount(2)];
  refused(await shop.cashier.send(made[0].turns([])), /Take a turn on the customer/);
  const answers = await Promise.all(made.map(({ turns }) => shop.cashier.send(turns([customer]))));
  assert.equal(answers.filter((answer) => answer.ok).length, 1, answers.map((answer) => answer.why).join(' '));
  refused(answers.find((answer) => !answer.ok), /240(\.0+)? over the credit limit of 2000/);

  const { sale, steps } = made[answers.findIndex((answer) => !answer.ok)];
  const Approval = await approved(shop, { Action: 'Credit', Subject: sale, Amount: 240 });
  const agreed = [steps[0], { ...steps[1], data: { ...steps[1].data, Approval } }];
  accepted(await shop.cashier.send(inTurn({ id }, { bills: [customer], shifts: [shop.shift] }, agreed)));
});

test('A clerk sells and takes money only in a drawer of their own', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  for (const who of ['other', 'desk', 'keeper']) refused(await shop[who].create('payment', payData(shop, { Sale: sale })), /own drawer/);
  for (const who of ['other', 'desk']) {
    const key = id();
    refused(await shop[who].create('sale', saleData(shop, key), key), /own drawer/);
  }
  accepted(await shop.cashier.create('payment', payData(shop, { Sale: sale })));

  const mine = (await shop.other.create('shift', shiftData(shop.staff.mia))).id;
  const [held, theirs] = [id(), id()];
  accepted(await shop.other.create('sale', saleData(shop, held, { Shift: mine, Cashier: shop.staff.mia }), held));
  accepted(await shop.other.create('payment', payData(shop, { Shift: mine, Sale: held })));
  // A ticket one clerk put on hold is finished by the other, but only in the drawer of who finishes it.
  accepted(await shop.other.create('sale', saleData(shop, theirs, { Shift: mine, Cashier: shop.staff.mia }), theirs));
  const complete = (Shift, Cashier) => shop.cashier.move(theirs, 'Complete', { Total: 0, CompletedAt: now(), Tenders: 0, Shift, Cashier, BusinessDate: DAY });
  refused(await complete(mine, shop.staff.mia), /own drawer/);
  accepted(await complete(shop.shift, shop.staff.jun));
});

test('A clerk gives no money back out of the drawer of somebody else, also with an approval', live, async () => {
  const shop = await start();
  const { sale, line, payment } = await sold(shop);
  const back = await newSale(shop, { Kind: 'Return', ReturnOf: sale, Reason: 'Broken', Approval: await approved(shop, { Action: 'Return', Subject: sale }) });
  accepted(await shop.cashier.create('saleLine', lineData(shop, back, { ReturnOf: line, Qty: -1, VatBack: -120, ExemptBack: 0, ListPrice: undefined })));
  const refund = payData(shop, { Kind: 'Refund', Sale: back, RefundOf: payment, Approval: await approved(shop, { Subject: back }) });
  refused(await shop.other.create('payment', refund), /own drawer/);
  accepted(await shop.cashier.create('payment', refund));
  const customer = id();
  accepted(await shop.cashier.create('customer', { LastName: 'Digal' }, customer));
  const layaway = await newSale(shop, { Kind: 'Layaway', Customer: customer, Basket: { lines: [{ item: shop.items.medicine, qty: 1 }], total: 112 } });
  const deposit = await shop.cashier.create('payment', payData(shop, { Kind: 'Deposit', Sale: layaway, Amount: 50 }));
  accepted(deposit);
  const returned = payData(shop, { Kind: 'DepositReturn', Sale: layaway, RefundOf: deposit.id, Amount: 50, Seq: 2, Approval: await approved(shop, { Action: 'DepositReturn', Subject: layaway }) });
  refused(await shop.desk.create('payment', returned), /own drawer/);
  accepted(await shop.cashier.create('payment', returned));
});

test('An owner or supervisor may use the drawer of somebody else, and the server writes their name on it', live, async () => {
  const shop = await start();
  const drawer = await openDrawer(shop);
  const userOf = async (entry) => (await shop.owner.get(entry)).data.UserId;
  const [noel, liza, jun] = await Promise.all([shop.staff.noel, shop.staff.liza, shop.staff.jun].map(userOf));
  const by = async (who, more) => {
    const made = await shop[who].create('payment', payData(shop, { Shift: drawer, Sale: await newSale(shop), Amount: 100, ...more }));
    accepted(made);
    return (await shop.owner.get(made.id)).data.EnteredBy;
  };
  assert.deepEqual([await by('supervisor', { EnteredBy: jun }), await by('owner'), await by('cashier', { EnteredBy: noel })], [noel, liza, jun]);

  const supplier = await shop.owner.create('supplier', { Name: 'Wholesaler' });
  accepted(supplier);
  const paid = { Supplier: supplier.id, Method: shop.methods.Cash, MethodKind: 'Cash', Amount: 40, Seq: 1, BusinessDate: DAY, PaidAt: now(), Shift: drawer };
  refused(await shop.keeper.create('supplierPayment', paid), /own drawer/);
  const bySupervisor = await shop.supervisor.create('supplierPayment', paid);
  accepted(bySupervisor);
  assert.equal((await shop.owner.get(bySupervisor.id)).data.EnteredBy, noel);

  const close = { Key: drawer, ClosedAt: now(), CountedCash: 260, ExpectedCash: 260, OverShort: 0, Report: {} };
  for (const who of ['other', 'desk']) refused(await shop[who].move(drawer, 'Close', close), /its own cashier/);
  refused(await shop.supervisor.move(drawer, 'Close', { ...close, ClosedBy: jun }), /1 other field was sent/);
  accepted(await shop.supervisor.move(drawer, 'Close', close));
  assert.equal((await shop.owner.get(drawer)).data.ClosedBy, noel);
});

test('A payment that arrives late goes to the shift it was taken in, and the next shift waits until that one is closed', live, async () => {
  const shop = await start();
  const morning = await openDrawer(shop);
  refused(await shop.cashier.create('shift', shiftData(shop.staff.jun)), /OneOpenShiftPerPersonAndDay/);
  const earlier = await newSale(shop);
  const late = await shop.cashier.create('payment', payData(shop, { Sale: earlier, Amount: 20 }));
  accepted(late);
  assert.equal((await shop.owner.get(late.id)).data.Shift, morning);
  const evening = await openDrawer(shop);
  assert.notEqual(evening, morning);
  assert.equal((await shop.owner.store.get(morning)).state, 'Closed');
  accepted(await shop.cashier.create('payment', payData(shop, { Shift: evening, Sale: await newSale(shop), Amount: 10 })));
});

/** The supervisor's own device. `lose` drops the answer to the next save that the server keeps, after it was kept. */
async function shakyDevice() {
  const wire = { lose: false, kept: [], refusals: [] };
  const send = async (url, options) => {
    const response = await fetch(url, options);
    if (!url.endsWith('/batch')) return response;
    if (!response.ok) { wire.refusals.push(await response.clone().text()); return response; }
    const isSale = options.body.includes('"saleLine"');
    if (isSale) wire.kept.push({ body: options.body, key: options.headers['Idempotency-Key'] });
    if (!isSale || !wire.lose) return response;
    wire.lose = false;
    throw new TypeError('fetch failed');
  };
  const document = packageDocument('shop');
  const api = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: document, fetch: send });
  await api.login('noel@staff.invalid', STAFF_PASSWORD);
  return { wire, api, offline: new OfflineStore(api, { packageDocument: document, selfTransitions: JSON.parse(readFileSync(new URL('../package/dist/self-transitions.json', import.meta.url), 'utf8')), timeZone: 'Asia/Manila', schedule: () => 0 }) };
}

test('A save that runs again after a left turn is cleared is kept once, also when its first answer is lost', live, async () => {
  const shop = await start();
  const shift = await openDrawer(shop);
  const leaveOne = async () => {
    const turn = id();
    accepted(await shop.cashier.send([{ op: 'create', contentType: 'turn', id: turn, data: { Shift: shift } }, { op: 'transition', id: turn, transition: 'Take' }]));
    return turn;
  };
  const sell = (store) => run(store, till.sell, { lines: [{ item: shop.items.service, qty: 1 }], payments: [{ method: shop.methods.Cash }] }, at(store, shift));
  const saved = async () => {
    const [payments, sales] = await Promise.all([shop.owner.store.list('payment', { where: { Shift: shift } }), shop.owner.store.list('sale', { where: { Shift: shift } })]);
    return [payments.length, sales.length, sales.filter((sale) => sale.state === 'Completed').length];
  };
  const { wire, api, offline } = await shakyDevice();

  let left = await leaveOne();
  await assert.rejects(sell(shop.cashier.store), /The owner or a supervisor clears it/);
  assert.deepEqual(await saved(), [0, 0, 0]);
  wire.lose = true;
  await assert.rejects(sell(api), { offline: true });
  assert.match(wire.refusals.join(' '), /left a change on this bill or shift half done/);
  assert.equal((await shop.owner.store.get(left)).state, 'Dropped');
  assert.deepEqual(await saved(), [1, 1, 1]);
  assert.equal(wire.kept.length, 1);
  assert.equal((await api.send(wire.kept[0].body, wire.kept[0].key)).replayed, true);
  assert.deepEqual(await saved(), [1, 1, 1]);

  left = await leaveOne();
  wire.refusals.length = 0;
  wire.lose = true;
  assert.equal((await sell(offline)).queued, true);
  assert.match(wire.refusals.join(' '), /left a change on this bill or shift half done/);
  for (let round = 0; round < 5 && offline.queue().length > 0; round++) await offline.sync();
  assert.equal(offline.queue().length, 0);
  assert.equal((await shop.owner.store.get(left)).state, 'Dropped');
  assert.equal(wire.kept.length, 4);
  assert.equal(new Set(wire.kept.slice(2).map(({ key }) => key)).size, 1);
  assert.deepEqual(await saved(), [2, 2, 2]);
  await sell(shop.cashier.store);
  assert.deepEqual(await saved(), [3, 3, 3]);
});

test('Rates that were replaced are refused from the day of the new ones', live, async () => {
  const shop = await start();
  const sale = await newSale(shop);
  const { ReplacedOn, Ended, ...old } = shop.tax.data;
  if (old.EffectiveFrom < DAY) await saveTaxRates(shop.owner.store, { data: { ...old, EffectiveFrom: DAY, PwdRate: 0.25 } });
  const settings = await shop.admin.list('taxSetting');
  assert.ok(settings.length >= 2);
  const [current, before] = [settings.find((entry) => entry.data.EffectiveFrom === DAY), settings.find((entry) => entry.data.EffectiveFrom < DAY && entry.data.ReplacedOn)];
  const medicine = { Item: shop.items.medicine, Description: 'Cough syrup', UnitPrice: 112, ListPrice: 112, DiscountKind: 'PWD', DiscountIds: 'PWD-1', Entitled: 1, People: 1, RemovesVat: true };
  refused(await shop.cashier.create('saleLine', lineData(shop, sale, { ...medicine, TaxSetting: before.id, DiscountRate: 0.2 })), /not those in force/);
  accepted(await shop.cashier.create('saleLine', lineData(shop, sale, { ...medicine, TaxSetting: current.id, DiscountRate: 0.25 })));
  shop.tax = current;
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
