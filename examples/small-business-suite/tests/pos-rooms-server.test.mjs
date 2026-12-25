// A sale charged to a room against a real server, and what the server refuses when the steps are written by hand. Skipped unless an empty server is named:
//   SUITE_SERVER=http://127.0.0.1:5102 SUITE_PASSWORD=<of admin> node --test tests/pos-rooms-server.test.mjs
// The server needs the settings in package/dist/self-transitions.example.txt. The test installs the hotel with its till; it can run again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ApiStore } from '../web/engine/api-store.mjs';
import { run } from '../web/engine/run.mjs';
import * as desk from '../web/parts/hotel/commands.mjs';
import * as till from '../web/parts/pos/commands.mjs';
import { guestsInHouse } from '../web/parts/pos/commands/room-charge.mjs';
import { withApproval } from '../web/parts/shared/approval.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { setUpBusiness } from '../tools/setup-business.mjs';
import { packageDocument, refuses } from './pos-helper.mjs';

const { SUITE_SERVER, SUITE_USER = 'admin', SUITE_PASSWORD = '' } = process.env;
const live = { skip: SUITE_SERVER ? false : 'SUITE_SERVER is not set', timeout: 300000 };
const STAFF_PASSWORD = 'Guard-Test-2026-xyz!';
const STAFF = 'Name,Position,SignIn\nLiza Ramos,Owner,liza\nNoel Baguio,Supervisor,noel\nJun Abella,Cashier,jun\nDan Lim,Front desk,dan\n';
const id = () => crypto.randomUUID();
const DAY = new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10);

let ready;
const start = () => (ready ??= prepare());
async function prepare() {
  await setUpBusiness({
    server: SUITE_SERVER, kind: 'hotel', admin: SUITE_USER, password: SUITE_PASSWORD, vat: true, from: '2025-01-01', business: { Name: 'Example Inn' }, staff: STAFF, passwords: () => ({ for: () => STAFF_PASSWORD }),
  }, (what, text) => assert.notEqual(what, 'differs', text));
  const signIn = async (name, password) => {
    const store = new ApiStore({ baseUrl: SUITE_SERVER, packageDocument: packageDocument('hotel') });
    await store.login(name, password);
    return store;
  };
  const [admin, ...people] = await Promise.all([signIn(SUITE_USER, SUITE_PASSWORD), ...['liza', 'noel', 'jun', 'dan'].map((name) => signIn(`${name}@staff.invalid`, STAFF_PASSWORD))]);
  const stores = Object.fromEntries(['liza', 'noel', 'jun', 'dan'].map((name, i) => [name, people[i]]));
  const staff = Object.fromEntries((await admin.list('staff')).map((entry) => [entry.data.Name.split(' ')[0].toLowerCase(), entry.id]));
  const methods = Object.fromEntries((await admin.list('payMethod')).map((entry) => [entry.data.Kind, entry.id]));
  const mark = id().slice(0, 8);
  const [type, room, item] = [id(), id(), id()];
  await admin.batch([
    { op: 'create', contentType: 'roomType', id: type, data: { Name: `Standard ${mark}`, Use: 'Guest', Capacity: 2 } },
    { op: 'create', contentType: 'room', id: room, data: { Code: mark, RoomType: type } },
    { op: 'create', contentType: 'roomRate', id: id(), data: { RoomType: type, Name: 'Normal', RoomOnly: 1120, DefaultFor: type } },
    { op: 'create', contentType: 'item', id: item, data: { Code: `R-${mark}`, Name: 'Lunch', Unit: 'plate', Kind: 'Service', Price: 224, TrackStock: false } },
  ], { key: id() });
  const inn = { staff, methods, room, item, code: mark, stores, shift: null };
  /** Runs a command as one of the staff, with approvals sent under the sign-in of the person they name. */
  inn.do = async (who, command, input) => {
    const store = stores[who];
    const give = async (steps) => stores[Object.keys(staff).find((name) => staff[name] === steps[0].data.ApprovedBy)].batch(steps, { key: id() });
    return (await run(store, withApproval(command, { give }), input, inn.ctx(who))).result;
  };
  inn.ctx = (who) => ({ now: new Date(), businessDate: DAY, user: stores[who].user, shift: inn.shift, settings: {}, id });
  // One person has one open shift a day, so a second run on the same server uses the one of the first.
  const [open] = await stores.jun.list('shift', { state: 'Open', where: { Cashier: staff.jun, BusinessDate: DAY } });
  inn.shift = open?.id ?? (await inn.do('jun', till.openShift, { drawer: `T-${id().slice(0, 8)}`, cashier: staff.jun, openingCash: 0 })).id;
  inn.booking = (await inn.do('dan', desk.book, { customer: { LastName: 'Santos', FirstName: 'Mila' }, rooms: [{ room }], arrival: DAY, departure: addDays(DAY, 1), adults: 1, checkInNow: true, source: 'WalkIn' })).booking;
  return inn;
}

const lunch = (inn, more = {}) => ({ lines: [{ item: inn.item, qty: 1 }], cashier: inn.staff.jun, payments: [{ method: 'ToRoom', booking: inn.booking, reference: `Room ${inn.code}, Mila Santos` }], ...more });
const onBill = async (inn, sale) => (await inn.stores.noel.list('folioLine', { where: { Sale: sale } })).map(({ id: line, state, data }) => ({ ...data, id: line, state }));

test('A cashier charges a sale to a room, and it is on the bill with the number of the sale', live, async () => {
  const inn = await start();
  assert.deepEqual((await guestsInHouse(inn.stores.jun, { date: DAY })).filter((guest) => guest.booking === inn.booking).map((guest) => [guest.guest, guest.rooms]), [['Mila Santos', [inn.code]]]);
  const { sale } = await inn.do('jun', till.sell, lunch(inn));
  const { state, data } = await inn.stores.noel.get(sale);
  const lines = await onBill(inn, sale);
  assert.equal(lines.length, 1);
  assert.deepEqual([state, lines[0].Booking, lines[0].Description, lines[0].LineTotal, lines[0].VatAmount], ['Completed', inn.booking, `From the till, sale ${data.Number}`, 224, 0]);
});

test('The server refuses a room charge that is not on the bill, or for less, or without a turn, or for a guest who is not staying', live, async () => {
  const inn = await start();
  const byHand = async (change) => inn.stores.jun.batch(change((await till.sell(inn.stores.jun, lunch(inn), inn.ctx('jun'))).steps), { key: id() });
  const isLine = (step) => step.contentType === 'folioLine';
  const turnOf = (steps) => steps.find((step) => step.data?.Bill === inn.booking)?.id;
  await refuses(byHand((steps) => steps.filter((step) => !isLine(step))), /must be on the bill/);
  await refuses(byHand((steps) => steps.map((step) => (isLine(step) ? { ...step, data: { ...step.data, UnitPrice: 1 } } : step))), /charge from the till/);
  await refuses(byHand((steps) => steps.filter((step) => step.id !== turnOf(steps))), /Take a turn/);
  await refuses(byHand((steps) => steps.filter((step) => isLine(step))), /Take a turn|charge from the till/);
  const tomorrow = (await inn.do('dan', desk.book, { customer: { LastName: 'Reyes' }, rooms: [{ room: inn.room }], arrival: addDays(DAY, 5), departure: addDays(DAY, 6), adults: 1 })).booking;
  await refuses(byHand((steps) => steps.map((step) => {
    if (step.data?.Bill === inn.booking) return { ...step, data: { ...step.data, Bill: tomorrow } };
    if (step.data?.ToBill) return { ...step, data: { ...step.data, ToBill: tomorrow } };
    return isLine(step) ? { ...step, data: { ...step.data, Booking: tomorrow } } : step;
  })), /staying now/);
});

test('The charge leaves the bill only with its sale, and goods taken back come off the bill', live, async () => {
  const inn = await start();
  const { sale } = await inn.do('jun', till.sell, lunch(inn));
  const [line] = await onBill(inn, sale);
  await refuses(inn.do('noel', desk.voidCharge, { booking: inn.booking, line: line.id, reason: 'Wrong', approvedBy: inn.staff.noel }), /came from the till/);
  const { steps } = await till.voidSale(inn.stores.noel, { sale, reason: 'Wrong room', voidedBy: inn.staff.noel }, inn.ctx('noel'));
  await refuses(inn.stores.noel.batch(steps.filter((step) => step.id !== sale), { key: id() }), /Void the whole sale|came from the till/);
  await inn.do('noel', till.voidSale, { sale, reason: 'Wrong room', voidedBy: inn.staff.noel });
  assert.deepEqual((await onBill(inn, sale)).map((row) => row.state), ['Voided']);

  const second = (await inn.do('jun', till.sell, lunch(inn))).sale;
  const cash = await till.returnGoods(inn.stores.jun, { sale: second, reason: 'Cold', approvedBy: inn.staff.noel, lines: 'all' }, inn.ctx('jun'));
  await inn.stores.noel.batch(cash.steps.filter((step) => step.contentType === 'approval'), { key: id() });
  const forCash = cash.steps.filter((step) => !['approval', 'folioLine'].includes(step.contentType))
    .map((step) => (step.data?.MethodKind === 'ToRoom' ? { ...step, data: { ...step.data, ToBill: undefined, Method: inn.methods.Cash, MethodKind: 'Cash' } } : step));
  await refuses(inn.stores.jun.batch(forCash, { key: id() }), /still on the bill of a room/);
  const back = await inn.do('jun', till.returnGoods, { sale: second, reason: 'Cold', approvedBy: inn.staff.noel, lines: 'all' });
  assert.deepEqual([back.offBill, back.refunded], [224, 0]);
  assert.deepEqual((await onBill(inn, back.id)).map((row) => [row.Kind, row.LineTotal, row.Booking]), [['Deduction', -224, inn.booking]]);
});
