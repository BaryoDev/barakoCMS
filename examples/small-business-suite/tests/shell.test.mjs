import { packageDocument } from '../web/package/suite.mjs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { clockWords } from '../web/shell/clock.mjs';
import { closedShiftOf, moveToShift } from '../web/shell/closed-shift.mjs';
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { addDays, datePresets, dayOf, daysBetween, eachDay, isDay, isWeekend, showDate, showTime } from '../web/shell/dates.mjs';
import { checkMoney, checkQuantity, money, parseMoney, parseQuantity, qty, sum } from '../web/shell/numbers.mjs';
import { csvCell, toCsv } from '../web/shell/csv.mjs';
import { errorText, isUncertain, refusalWords } from '../web/shell/errors.mjs';
import { makeDrafts, makeStorage } from '../web/shell/storage.mjs';
import { makeRegistry, mayOpen } from '../web/shell/registry.mjs';
import { makeHash, makeRouter, parseHash } from '../web/shell/router.mjs';
import { makeRunner } from '../web/shell/runner.mjs';
import { watchQueue, linesOf } from '../web/shell/connect-server.mjs';
import { keepSession, savedSession } from '../web/shell/saved-session.mjs';
import { makeSession, newId } from '../web/shell/session.mjs';
import { makeToasts } from '../web/shell/notices.mjs';
import { matchOptions } from '../web/shell/picker.mjs';
import { sortRows, totalsOf } from '../web/shell/table.mjs';
import { placeBars } from '../web/shell/timeline.mjs';
import { statusWords } from '../web/shell/app-shell.mjs';
import { bindKey, dropLayer, keyName, onKeyDown, pushLayer } from '../web/shell/hotkeys.mjs';
import { copyIsCurrent } from '../tools/copy-package-to-web.mjs';

const Nothing = () => null;

test('An amount is read as people type it, and never as a different amount', () => {
  const good = { '1250.5': '1250.50', '1,250.50': '1250.50', 'PHP 90': '90.00', ' 007 ': '7.00', '.5': '0.50', '12.': '12.00', '1,234,567': '1234567.00', '-0': '0.00' };
  assert.equal(Object.keys(good).length, 8);
  for (const [typed, value] of Object.entries(good)) assert.equal(parseMoney(typed).value, value, typed);
  const bad = { '1,50': 'unreadable', '12,34,567': 'unreadable', abc: 'unreadable', '1.2.3': 'unreadable', '1e3': 'unreadable', '.': 'unreadable', '1.005': 'places', '-5': 'negative', '1234567890123456': 'long' };
  assert.equal(Object.keys(bad).length, 9);
  for (const [typed, why] of Object.entries(bad)) assert.equal(parseMoney(typed).error, why, typed);
  assert.equal(parseMoney('').empty, true);
  assert.equal(parseMoney('-5', { allowNegative: true }).value, '-5.00');
});

test('Large amounts keep every centavo', () => {
  assert.equal(parseMoney('9,007,199,254,740.99').value, '9007199254740.99');
  assert.equal(money('9007199254740.99'), '9,007,199,254,740.99');
  assert.equal(sum(['0.10', '0.20', 0.1, null, '']).toFixed(2), '0.40');
});

test('Amounts and quantities are checked with a sentence', () => {
  assert.equal(checkMoney('', { required: true }), 'Type an amount.');
  assert.equal(checkMoney(''), '');
  assert.equal(checkMoney('0.99', { min: 1 }), 'This must be 1.00 or more.');
  assert.equal(checkMoney('-1', { min: 0 }), 'This cannot be below zero.');
  assert.equal(checkMoney('100.01', { max: 100 }), 'This can be 100.00 at most.');
  assert.equal(checkMoney('100', { min: 1, max: 100 }), '');
  assert.equal(checkQuantity('1.5', { places: 0 }), 'Use whole numbers only.');
  assert.equal(checkQuantity('1.234', {}), '');
  assert.equal(parseQuantity('2.500').value, '2.500');
});

test('Figures are shown with marks at the thousands', () => {
  assert.equal(money(1250.5), '1,250.50');
  assert.equal(money('-1250.5', { currency: true }), '-PHP 1,250.50');
  assert.equal(money(0), '0.00');
  assert.equal(money(null), '');
  assert.equal(qty('1200.500'), '1,200.5');
  assert.equal(qty('100'), '100');
  assert.equal(qty('10.00'), '10');
});

test('A day is a Manila day whatever the clock of the device says', () => {
  assert.equal(dayOf('2026-12-24T15:59:59Z'), '2026-12-24');
  assert.equal(dayOf('2026-12-24T16:00:00Z'), '2026-12-25');
  assert.equal(showTime('2026-12-24T16:05:00Z'), '25 Dec, 12:05 AM');
  assert.equal(showTime('nonsense'), '');
});

test('Days are added and counted across months, years and leap days', () => {
  assert.equal(addDays('2028-02-28', 1), '2028-02-29');
  assert.equal(addDays('2026-12-31', 1), '2027-01-01');
  assert.equal(daysBetween('2026-12-24', '2027-01-02'), 9);
  assert.deepEqual(eachDay('2026-12-30', '2027-01-01'), ['2026-12-30', '2026-12-31', '2027-01-01']);
  assert.deepEqual(eachDay('2026-12-30', '2026-12-29'), []);
  assert.equal(isDay('2026-02-30'), false);
  assert.equal(isWeekend('2026-12-26'), true);
  assert.equal(showDate('2026-12-24'), 'Thu 24 Dec 2026');
  assert.throws(() => addDays('', 1), RangeError);
});

test('The report presets start the week on Monday', () => {
  const presets = Object.fromEntries(datePresets('2026-12-27').map((p) => [p.id, [p.from, p.to]]));
  assert.equal(Object.keys(presets).length, 5);
  assert.deepEqual(presets.week, ['2026-12-21', '2026-12-27']);
  assert.deepEqual(presets['last-month'], ['2026-11-01', '2026-11-30']);
});

test('A spreadsheet cannot be made to run a cell, and a negative amount stays a number', () => {
  assert.equal(csvCell('=1+1'), "'=1+1");
  assert.equal(csvCell('  @SUM(A1)'), "'  @SUM(A1)");
  assert.equal(csvCell('+63 900'), "'+63 900");
  assert.equal(csvCell('-cmd'), "'-cmd");
  assert.equal(csvCell('-12.50'), '-12.50');
  assert.equal(csvCell('Cruz, "Ben"'), '"Cruz, ""Ben"""');
  const text = toCsv([{ key: 'a.b', title: 'Name' }, { key: 'm', title: 'Total', type: 'money' }], [{ a: { b: '=x' }, m: 5 }, { a: null, m: '-1' }]);
  assert.equal(text, "Name,Total\r\n'=x,5.00\r\n,-1.00\r\n");
});

test('Every refusal becomes plain words, and server phrases that say nothing are left out', () => {
  assert.equal(errorText({ status: 403, message: 'Forbidden.' }).detail, '');
  const taken = errorText({ status: 409, message: 'Room 204 is taken on 24 Dec.' });
  assert.equal(taken.title, 'This was already taken or changed');
  assert.equal(taken.detail, 'Room 204 is taken on 24 Dec.');
  for (const slow of [{ status: 500, message: 'NullReferenceException at X' }, { status: 0, offline: true, cause: { name: 'TimeoutError' } }]) {
    const { title, detail, todo } = errorText(slow);
    assert.match(title, /slow/);
    assert.match(detail, /not saved yet/);
    assert.match(todo, /Do not enter it a second time/);
    assert.doesNotMatch(`${title} ${detail} ${todo}`, /500|Reference/);
  }
  assert.equal(errorText({ status: 503, message: '' }).retry, true);
  assert.equal(errorText(new TypeError('Failed to fetch')).title, 'No connection');
  assert.equal(errorText('Pick a room').title, 'Pick a room');
  assert.equal(errorText(undefined).title, 'That did not work');
  assert.equal(isUncertain({ status: 502 }), true);
  assert.equal(isUncertain({ status: 0, offline: true }), true);
  assert.equal(isUncertain({ status: 422 }), false);
});

test('A session is found only while somebody is signed in to a server', () => {
  assert.equal(savedSession(), null);
  keepSession({ user: { username: 'carla@staff.invalid' }, tenant: null, token: 'made-up' });
  assert.equal(savedSession().user.username, 'carla@staff.invalid');
  keepSession({ token: 'made-up' });
  assert.equal(savedSession(), null, 'Tokens without a person are no session.');
  keepSession({ user: { username: 'carla@staff.invalid' } });
  keepSession(null);
  assert.equal(savedSession(), null);
});

test('Typing is kept in memory when the browser refuses storage', () => {
  const refusing = { getItem() { throw new Error('no'); }, setItem() { throw new Error('no'); }, removeItem() { throw new Error('no'); } };
  for (const local of [null, refusing]) {
    const store = makeStorage(local);
    store.set('a', { x: 1 });
    assert.deepEqual(store.get('a'), { x: 1 });
    store.remove('a');
    assert.equal(store.get('a', 'none'), 'none');
  }
});

test('A draft belongs to one person in one business and is dropped after two weeks', () => {
  let who = 'inn:mark';
  let now = 1000;
  const store = makeStorage(null);
  const drafts = makeDrafts(store, () => who, () => now);
  drafts.save('booking', { guest: 'Ana' });
  assert.deepEqual(drafts.load('booking').values, { guest: 'Ana' });
  who = 'inn:joy';
  assert.equal(drafts.load('booking'), null);
  who = 'inn:mark';
  now += 15 * 86400000;
  assert.equal(drafts.load('booking'), null);
  assert.equal(store.keys('draft:').length, 1);
  drafts.prune();
  assert.equal(store.keys('draft:').length, 0);
});

test('A part shows only the screens a role may use, in order', () => {
  const r = makeRegistry();
  r.registerPart({ id: 'reports', screens: [{ id: 'z', title: 'Z', component: Nothing }] });
  r.registerPart({ id: 'hotel', screens: [
    { id: 'bills', title: 'Bills', roles: ['Front desk'], component: Nothing, order: 20 },
    { id: 'hotel-calendar', title: 'Calendar', component: Nothing, order: 10 },
    { id: 'folio', title: 'Folio', component: Nothing, hidden: true },
  ] });
  r.registerPart({ id: 'reports', screens: [{ id: 'hotel-day', title: 'Hotel day', roles: ['Bookkeeper'], component: Nothing, order: 1 }] });
  const seen = (role) => r.visibleParts(role).map((p) => [p.title, p.screens.map((s) => s.route)]);
  assert.deepEqual(seen('front-desk'), [['Hotel', ['hotel-calendar', 'hotel-bills']], ['Reports', ['reports-z']]]);
  assert.deepEqual(seen('Housekeeping'), [['Hotel', ['hotel-calendar']], ['Reports', ['reports-z']]]);
  assert.deepEqual(seen('Owner')[1], ['Reports', ['reports-hotel-day', 'reports-z']]);
  assert.equal(r.findScreen('hotel-folio').title, 'Folio');
  assert.equal(mayOpen({ roles: ['Cashier'] }, ''), false);
  assert.throws(() => r.registerPart({ id: 'hotel', screens: [{ id: 'bills', title: 'x', component: Nothing }] }), /registered twice/);
  assert.throws(() => r.registerPart({ id: 'hotel', screens: [{ id: 'Big Name', title: 'x', component: Nothing }] }), /small letters/);
});

test('An address holds only letters, digits and hyphens, and keeps the id', () => {
  const id = newId();
  assert.match(id, /^[0-9a-f]{8}-[0-9a-f]{4}-[47][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  assert.match(makeHash('hotel-folio', { id }), /^#[A-Za-z0-9-]+$/);
  assert.deepEqual(parseHash(makeHash('hotel-folio', { id })), { route: 'hotel-folio', params: { id } });
  assert.deepEqual(parseHash('#hotel-calendar'), { route: 'hotel-calendar', params: {} });
  assert.deepEqual(parseHash('#<script>'), { route: '', params: {} });
  assert.equal(makeHash('hotel-folio', { id: 'a b' }), '#hotel-folio');
});

function fakeWindow({ refuse = false } = {}) {
  const on = {};
  const win = {
    location: { hash: '' },
    history: { state: null, pushState(state, _, hash) { if (refuse) throw new Error('refused'); this.state = state; win.location.hash = hash; } },
    addEventListener: (name, fn) => { on[name] = fn; },
    fire: (name) => on[name]?.(),
  };
  return win;
}

test('Moving to a screen passes its values on, also in a frame that refuses history', () => {
  for (const refuse of [false, true]) {
    const router = makeRouter(fakeWindow({ refuse }));
    const seen = [];
    router.subscribe((at) => seen.push(at));
    router.navigate('hotel-folio', { id: 'x1', tab: 'pay' });
    assert.deepEqual(router.current(), { route: 'hotel-folio', params: { tab: 'pay', id: 'x1' } });
    assert.equal(seen.length, 1);
  }
});

/** A window with a history like that of a browser: a link adds an entry without state, and Back returns to an entry with its own. */
function browserWindow({ refuse = false } = {}) {
  const on = {};
  const entries = [{ hash: '', state: null }];
  let at = 0;
  const fire = (name) => on[name]?.();
  const add = (hash, state) => { entries.splice(at + 1, entries.length, { hash, state }); at += 1; };
  const allowed = (fn) => (state, _, hash) => { if (refuse) throw new Error('refused'); fn(state, hash); };
  const link = (hash) => { if (hash === entries[at].hash) return; add(hash, null); fire('popstate'); fire('hashchange'); };
  return {
    location: { get hash() { return entries[at].hash; }, set hash(hash) { link(hash); } },
    history: { get state() { return entries[at].state; }, pushState: allowed((state, hash) => add(hash, state)), replaceState: allowed((state, hash) => { entries[at] = { hash, state }; }) },
    addEventListener: (name, fn) => { on[name] = fn; },
    link,
    move(by) { at += by; fire('popstate'); fire('hashchange'); },
    get length() { return entries.length; },
  };
}
const clickMenu = (win, router, route) => { if (!router.menu?.(route)) win.link(makeHash(route)); };

test('A menu link opens a screen without what an earlier visit was given', () => {
  for (const refuse of [false, true]) {
    const win = browserWindow({ refuse });
    const router = makeRouter(win);
    router.navigate('hotel-new', { room: 'r1', from: '2026-01-02' });
    assert.deepEqual(router.current().params, { room: 'r1', from: '2026-01-02' });
    clickMenu(win, router, 'hotel-desk');
    clickMenu(win, router, 'hotel-new');
    assert.deepEqual(router.current(), { route: 'hotel-new', params: {} }, `refuse ${refuse}`);
  }
});

test('The menu link of the open screen opens it again without what was passed or chosen, and otherwise leaves it as it is', () => {
  for (const refuse of [false, true]) {
    const win = browserWindow({ refuse });
    const router = makeRouter(win);
    router.navigate('inventory-receive', { free: true });
    const first = router.visit();
    assert.equal(router.menu('inventory-receive'), true);
    assert.deepEqual(router.current(), { route: 'inventory-receive', params: {} });
    assert.notEqual(router.visit(), first);
    const fresh = router.visit();
    router.menu('inventory-receive');
    assert.equal(router.visit(), fresh, 'nothing was passed or chosen, so what was typed stays');
    router.view().kept.set('find', 'rice');
    router.menu('inventory-receive');
    assert.notEqual(router.visit(), fresh);
    assert.equal(router.view().kept.size, 0);
  }
});

test('Back brings what a screen was given to look at, and not what was for filling in a form once', () => {
  const win = browserWindow();
  const router = makeRouter(win);
  router.navigate('construction-project', { id: 'p1', tab: 'billings' });
  router.navigate('hotel-new', { room: 'r1' }, { once: true });
  assert.deepEqual(router.current().params, { room: 'r1' });
  router.navigate('hotel-desk');
  win.move(-1);
  assert.deepEqual(router.current(), { route: 'hotel-new', params: {} });
  win.move(-1);
  assert.deepEqual(router.current(), { route: 'construction-project', params: { tab: 'billings', id: 'p1' } });
  win.move(1);
  assert.deepEqual(router.current(), { route: 'hotel-new', params: {} });
});

test('Back and the way from an entry to its list keep the filter and the place; the menu does not', () => {
  for (const refuse of [false, true]) {
    const win = browserWindow({ refuse });
    const router = makeRouter(win);
    const filter = () => [router.view().kept.get('find'), router.view().scroll];
    const openEntry = () => {
      clickMenu(win, router, 'hotel-desk');
      clickMenu(win, router, 'inventory-orders');
      assert.deepEqual(filter(), [undefined, 0], 'the menu starts clean');
      router.view().kept.set('find', 'rice');
      router.view().scroll = 900;
      router.navigate('inventory-order', { id: 'o1' });
      assert.deepEqual(filter(), [undefined, 0], 'the entry has its own');
    };
    openEntry();
    win.move(-1);
    assert.deepEqual(filter(), ['rice', 900], `Back, refuse ${refuse}`);
    openEntry();
    router.navigate('inventory-receive', { id: 'o1' });
    router.navigate('inventory-orders');
    assert.deepEqual(filter(), ['rice', 900], 'from the entry to its list');
    openEntry();
    router.navigate('inventory-orders', {}, { fresh: true });
    assert.deepEqual(filter(), [undefined, 0], 'after a save, so that no filter hides what is new');
    router.view().kept.set('find', 'salt');
    openEntry();
    clickMenu(win, router, 'inventory-orders');
    assert.deepEqual(filter(), [undefined, 0], 'from the entry by the menu');
  }
});

test('A business sees only the reports of the parts it uses', () => {
  const r = makeRegistry();
  const component = () => null;
  r.registerPart({ id: 'hotel', screens: [{ id: 'desk', title: 'Desk', component }] });
  r.registerPart({ id: 'pos', screens: [{ id: 'sell', title: 'Sell', component }] });
  r.registerPart({ id: 'reports', for: 'hotel', screens: [{ id: 'rooms', title: 'Rooms', component }, { id: 'day', title: 'Day', component, for: ['hotel', 'pos'] }] });
  r.registerPart({ id: 'setup', screens: [{ id: 'staff', title: 'Staff', component }] });
  const seen = (only) => r.visibleParts('Owner', only).flatMap((p) => p.screens.map((s) => s.route));
  assert.deepEqual(seen(['pos', 'books']), ['pos-sell', 'reports-day', 'setup-staff']);
  assert.deepEqual(seen(['hotel']), ['hotel-desk', 'reports-rooms', 'reports-day', 'setup-staff']);
  assert.equal(seen().length, 5);
});

test('A screen has another name, or no place in the menu, only beside the part that makes it unclear', () => {
  const r = makeRegistry();
  const component = () => null;
  r.registerPart({ id: 'hotel', screens: [{ id: 'shift', title: 'Shift', beside: { pos: 'Desk shift' }, component }] });
  r.registerPart({ id: 'pos', screens: [{ id: 'shift', title: 'Shift', beside: { hotel: 'Till shift' }, component }, { id: 'list', title: 'List', notBeside: 'hotel', component }] });
  const seen = (only) => r.visibleParts('Owner', only).flatMap((p) => p.screens.map((s) => s.title));
  assert.deepEqual(seen(['hotel', 'books']), ['Shift']);
  assert.deepEqual(seen(['pos', 'inventory']), ['Shift', 'List']);
  assert.deepEqual(seen(['hotel', 'pos']), ['Desk shift', 'Till shift']);
  assert.deepEqual(seen(), ['Desk shift', 'Till shift'], 'a business that names no parts uses them all');
  assert.deepEqual([r.findScreen('hotel-shift').title, r.findScreen('pos-list').title], ['Shift', 'List'], 'what was registered stays, and the address works');
});

test('After a lost answer the same command is sent again with the same ids and time', async () => {
  const sent = [];
  let answers = [() => { throw Object.assign(new Error(''), { status: 0 }); }, () => ({ ok: true }), () => ({ ok: true })];
  let clock = 0;
  const said = [];
  const run = makeRunner({
    ctx: { id: newId, get now() { return new Date(++clock); }, businessDate: '2026-12-24', user: { id: 'u' }, tenant: { id: 't' } },
    toasts: { good: (m) => said.push(m) },
    submit: async (command, input, ctx) => { sent.push([ctx.id(), ctx.id(), ctx.now.getTime()]); return answers.shift()(); },
  });
  const pay = () => {};
  await assert.rejects(run(pay, { amount: '5' }));
  await run(pay, { amount: '5' }, { saved: 'Saved' });
  await run(pay, { amount: '5' });
  assert.equal(sent.length, 3);
  assert.deepEqual(sent[1], sent[0]);
  assert.notDeepEqual(sent[2], sent[1]);
  assert.deepEqual(said, ['Saved']);
});

test('A save that waits for the internet says so', async () => {
  const said = [];
  const queued = [true, false];
  const run = makeRunner({
    ctx: { id: newId, now: new Date(), businessDate: '2026-12-24', user: { id: 'u' }, tenant: { id: 't' } }, toasts: { good: (m) => said.push(m) },
    submit: async () => ({ queued: queued.shift() }),
  });
  await run(() => {}, {}, { saved: { title: 'Room 204 is clean', detail: 'Marked now.' } });
  await run(() => {}, {}, { saved: { title: 'Room 204 is clean', detail: 'Marked now.' } });
  assert.equal(said.length, 2);
  assert.match(said[0].detail, /^Marked now\. No internet: it is kept on this device/);
  assert.equal(said[1].detail, 'Marked now.');
});

test('The news that an entry is sent later turns into what went wrong once the server refuses it', async () => {
  const toasts = makeToasts();
  const keys = ['k1', 'k2', 'k3'];
  const run = makeRunner({
    ctx: { id: newId, now: new Date(), businessDate: '2026-12-24', user: { id: 'u' }, tenant: { id: 't' } }, toasts, submit: async () => ({ queued: true, key: keys.shift() }),
  });
  const tell = {};
  const steps = [{ op: 'create', contentType: 'payment', id: 'p1', data: {} }];
  let items = [];
  const store = { status: { online: true }, queue: () => items, definition: () => ({ displayName: 'Payment' }), on: (what, fn) => { tell[what] = fn; } };
  watchQueue(store, { lasting: true, news: toasts });
  await run(() => {}, {}, { saved: { title: 'Payment of 300.00 taken', undo: () => {} } });

  items = [{ key: 'other', steps, status: 'conflict', message: 'Only 0 left.' }, { key: 'k1', steps, status: 'waiting' }];
  tell.queue();
  assert.deepEqual(toasts.list().map((t) => [t.tone, t.title]), [['good', 'Payment of 300.00 taken']]);
  items = [{ key: 'k1', steps, status: 'conflict', message: 'This bill is settled.' }];
  tell.queue();
  tell.queue();
  assert.equal(toasts.list().length, 1);
  const [{ tone, title, detail, undo }] = toasts.list();
  assert.deepEqual([tone, title, undo], ['bad', 'Not accepted: Payment of 300.00 taken', undefined]);
  assert.match(detail, /^This bill is settled\. It is not saved on the server\. Press "Not accepted"/);
  toasts.close(toasts.list()[0].id);
  tell.queue();
  assert.equal(toasts.list().length, 0);
});

test('A save that waits behind a refused entry says so, and not that the internet is gone', async () => {
  const said = [];
  const run = makeRunner({
    ctx: { id: newId, now: new Date(), businessDate: '2026-12-24', user: { id: 'u' }, tenant: { id: 't' } },
    toasts: { good: () => assert.fail('It was called saved.'), info: (m) => said.push(m) }, submit: async () => ({ queued: true, behind: true }),
  });
  await run(() => {}, {}, { saved: 'Stock moved' });
  await run(() => {}, {});
  assert.deepEqual(said.map((m) => m.title), ['Stock moved: kept, not sent yet', 'Kept, not sent yet']);
  assert.match(said[0].detail, /^It builds on an entry that was not accepted, so it waits on this device and no list counts it yet\./);
});

test('A save the slow server has not confirmed is never called saved', async () => {
  const said = [];
  const run = makeRunner({
    ctx: { id: newId, now: new Date(), businessDate: '2026-12-24', user: { id: 'u' }, tenant: { id: 't' } }, isSlow: () => true,
    toasts: { good: () => assert.fail('It was called saved.'), info: (m) => said.push(m) }, submit: async () => ({ queued: true }),
  });
  await run(() => {}, {}, { saved: 'Payment saved' });
  await run(() => {}, {});
  assert.equal(said.length, 2);
  assert.match(said[0].title, /^Not saved yet/);
  assert.match(said[0].detail, /keeps trying by itself\. Do not enter it a second time\./);
});

test('A refusal of a value that is taken names the field, and a place in a list says what to do', () => {
  const taken = (rule, type) => `The rule '${rule}' on '${type}' allows one entry per value, and another entry already holds this one.`;
  const definitionOf = () => ({ fields: [{ name: 'Room' }, { name: 'Night', displayName: 'Night of' }], uniqueness: [{ name: 'OnePlace', fields: ['Booking', 'Seq'] }, { name: 'OneGuest', fields: ['Room', 'Night'] }] });
  assert.match(refusalWords(taken('OnePlace', 'payment'), definitionOf), /^Another device saved an entry on the same record first\./);
  assert.match(refusalWords(taken('OneGuest', 'roomNight'), definitionOf), /^Another entry already has the same room and night of\./);
  assert.match(errorText({ status: 409, message: taken('OneGuest', 'roomNight') }).detail, /^Another entry already has the same value\./);
  assert.match(refusalWords('Somebody else changed this at the same moment. Look at it again.'), /^Another device saved an entry on the same record first\./);
  assert.equal(refusalWords('Only 0 left.'), 'Only 0 left.');
  assert.equal(refusalWords(null), null);
});

test('What was refused is told in full in words, with names in place of ids', async () => {
  const definition = (name) => ({ payment: { displayName: 'Payment', fields: [{ name: 'Booking', type: 'reference' }, { name: 'Method', type: 'reference' }, { name: 'Amount', type: 'money' }] }, booking: { displayName: 'Booking', fields: [] } })[name];
  const entries = { b1: { type: 'booking', data: { GuestName: 'Ana Reyes', Number: 'B-1' } }, m1: { data: { Name: 'Cash' } } };
  const store = { definition, get: async (id) => entries[id] ?? Promise.reject(new Error('not here')) };
  const pay = (Booking, Amount) => ({ op: 'create', contentType: 'payment', id: `p${Amount}`, data: { Booking, Method: 'm1', Amount, Seq: 2 } });
  assert.deepEqual(await linesOf(store, [pay('b1', 1300), { op: 'transition', id: 'b1', transition: 'CheckIn' }]), ['Payment: booking Ana Reyes, method Cash, amount 1,300.00', 'Booking Ana Reyes: check in']);
  assert.deepEqual(await linesOf(store, [pay('unknown', 5)]), ['Payment: booking not known on this device, method Cash, amount 5.00']);
  const many = await linesOf(store, Array.from({ length: 9 }, (_, i) => pay('b1', i + 1)));
  assert.equal(many.length, 9);
  assert.equal(many.at(-1), 'Payment: booking Ana Reyes, method Cash, amount 9.00');
});

test('The status line shows the queue, and stays calm while a save is on its way', () => {
  const tell = {};
  const steps = [{ op: 'create', contentType: 'turn', id: 't1' }, { op: 'transition', id: 't1', transition: 'Take' }, { op: 'create', contentType: 'payment' }, { op: 'create', contentType: 'folioLine' }];
  let state = { online: true, needsSignIn: false, waiting: 0, conflicts: 0 };
  let items = [];
  const store = { get status() { return state; }, queue: () => items, definition: () => ({ displayName: 'Payment' }), on: (what, fn) => { tell[what] = fn; } };
  const waits = [];
  const seen = [];
  const watched = watchQueue(store, { lasting: true, later: (fn) => { waits.push(fn); return 1; } });
  watched.onStatus((status) => seen.push(status));

  state = { ...state, waiting: 1 };
  items = [{ key: 'k1', steps, status: 'waiting' }];
  tell.queue();
  assert.equal(seen.length, 0);
  assert.equal(waits.length, 1);
  waits[0]();
  assert.deepEqual(seen.map((s) => s.waiting), [1]);
  assert.equal(watched.status().items[0].title, 'Payment, with 1 more');

  state = { ...state, waiting: 2, online: false };
  tell.queue();
  assert.deepEqual([seen.length, watched.status().online, watched.status().waiting], [2, false, 2]);

  state = { ...state, waiting: 1, conflicts: 1, online: true };
  items = [{ key: 'k1', steps, status: 'conflict', message: 'The room is taken.' }];
  tell.change();
  assert.deepEqual([watched.status().refused, watched.status().items[0].status, watched.status().items[0].again], [1, 'conflict', false]);

  items = [{ key: 'k1', steps: [{ op: 'create', contentType: 'supplierPayment', id: 's1', data: { Supplier: 'x' } }], status: 'conflict', message: 'Somebody else changed this at the same moment.' }];
  tell.change();
  assert.equal(watched.status().items[0].again, true);
  assert.match(watched.status().items[0].message, /Press "Enter it again"/);
});

test('A clear refusal is not a retry: the corrected entry gets new ids', async () => {
  const ids = [];
  const run = makeRunner({
    ctx: { id: newId, now: new Date(), businessDate: '2026-12-24', user: { id: 'u' }, tenant: { id: 't' } }, toasts: { good() {} },
    submit: async (command, input, ctx) => { ids.push(ctx.id()); throw Object.assign(new Error(''), { status: 422 }); },
  });
  const pay = () => {};
  await assert.rejects(run(pay, {}));
  await assert.rejects(run(pay, {}));
  assert.equal(ids.length, 2);
  assert.notEqual(ids[0], ids[1]);
});

test('The shared context is always current', () => {
  let now = new Date('2026-12-24T15:59:00Z');
  const s = makeSession(() => now);
  assert.equal(s.ctx.businessDate, '2026-12-24');
  now = new Date('2026-12-24T16:01:00Z');
  assert.equal(s.ctx.businessDate, '2026-12-25');
  s.ctx.update({ shift: 's1' });
  s.ctx.update({ businessDate: '2026-12-24' });
  assert.equal(s.ctx.shift, 's1');
  assert.equal(s.ctx.businessDate, '2026-12-24');
  s.ctx.update({ shift: null });
  assert.equal(s.ctx.shift, null);
});

test('News replaces older news, an error stays until it is closed', () => {
  const t = makeToasts();
  t.good('One');
  const failed = t.bad({ status: 403 });
  t.good('Two');
  assert.deepEqual(t.list().map((x) => x.title), ['Your role may not do this', 'Two']);
  t.moved();
  assert.equal(t.list().length, 2);
  t.moved();
  assert.deepEqual(t.list().map((x) => x.title), ['Your role may not do this']);
  t.close(failed);
  assert.equal(t.list().length, 0);
});

test('Searching finds every word and puts an exact code first', () => {
  const items = [{ id: '1', title: 'Water 4800', code: '9' }, { id: '2', title: 'Coffee', sub: 'Drinks', code: '4800' }, { id: '3', title: 'Bath towel large' }];
  assert.deepEqual(matchOptions(items, '4800').map((o) => o.id), ['2', '1']);
  assert.deepEqual(matchOptions(items, 'large tow').map((o) => o.id), ['3']);
  assert.equal(matchOptions(items, ' ').length, 3);
  assert.equal(matchOptions(items, 'zzz').length, 0);
});

test('Money sorts by amount, blanks go last either way, totals are exact', () => {
  const columns = [{ key: 'Name' }, { key: 'Total', type: 'money', total: true }, { key: 'Share', total: '100%' }];
  const rows = [{ Name: 'a', Total: '100.00' }, { Name: 'b', Total: null }, { Name: 'c', Total: '9.10' }, { Name: 'd', Total: 20.2 }];
  const names = (sort) => sortRows(rows, columns, sort).map((r) => r.Name).join('');
  assert.equal(names('Total'), 'cdab');
  assert.equal(names('-Total'), 'adcb');
  assert.equal(names(''), 'abcd');
  assert.equal(totalsOf(columns, rows).Total.toFixed(2), '129.30');
  assert.equal(totalsOf(columns, rows).Share, '100%');
});

test('Two guests share a changeover day on one line, a clash takes a second line', () => {
  const bar = (id, from, to) => ({ id, from, to });
  const fine = placeBars([bar('b', '2026-12-24', '2026-12-26'), bar('a', '2026-12-22', '2026-12-24')], '2026-12-20', 14);
  assert.equal(fine.placed.length, 2);
  assert.equal(fine.lanes, 1);
  assert.deepEqual(fine.placed.map((p) => [p.bar.id, p.left, p.right, p.first, p.last]), [['a', 2.5, 4.5, 2, 3], ['b', 4.5, 6.5, 4, 5]]);
  assert.equal(placeBars([bar('a', '2026-12-22', '2026-12-25'), bar('b', '2026-12-24', '2026-12-26')], '2026-12-20', 14).lanes, 2);
  const cut = placeBars([bar('a', '2026-12-10', '2026-12-21'), bar('gone', '2026-12-01', '2026-12-05')], '2026-12-20', 14);
  assert.equal(cut.placed.length, 1);
  assert.equal(cut.placed[0].cutLeft, true);
  assert.deepEqual(placeBars([bar('a', '2026-12-20', '2026-12-20')], '2026-12-20', 14, true).placed.map((p) => [p.left, p.right]), [[0, 1]]);
});

test('The status line says what a person needs to know', () => {
  assert.equal(statusWords({ mode: 'server', online: false, waiting: 3, refused: 0 }).sub, '3 waiting to send');
  assert.equal(statusWords({ mode: 'server', online: true, waiting: 0, refused: 1 }).tone, 'bad');
  const slow = statusWords({ mode: 'server', online: false, slow: true, waiting: 2, refused: 0 });
  assert.deepEqual([slow.title, slow.sub, slow.tone], ['Not saved yet', '2 kept here, trying again', 'wait']);
  assert.equal(statusWords({ mode: 'demo', lasting: false }).sub, 'Lost when this page closes');
});

test('A shortcut works on the top layer only, once for a held key, and not while typing letters', () => {
  const hits = [];
  const press = (over) => { const e = { key: 'F9', target: null, preventDefault() { this.defaultPrevented = true; }, ...over }; onKeyDown(e); return e; };
  const drops = [bindKey('F9', 0, () => hits.push('page')), bindKey('A', 0, () => hits.push('letter'))];
  press();
  assert.equal(press({ repeat: true }).defaultPrevented, true);
  const layer = pushLayer();
  press();
  dropLayer(layer);
  press({ key: 'a', target: { matches: () => true } });
  press({ key: 'a' });
  drops.forEach((drop) => drop());
  press();
  assert.deepEqual(hits, ['page', 'letter']);
  assert.equal(keyName({ key: 'Enter', ctrlKey: true }), 'Ctrl+Enter');
});

test('The browser has the same package as the server', () => {
  assert.equal(copyIsCurrent(), true, 'run node tools/copy-package-to-web.mjs');
});

test('A device clock is compared with the server, and a few minutes are let go', async () => {
  const heard = [];
  let off = 0;
  const fetch = async () => new Response('{}', { headers: { date: new Date(Date.now() - off).toUTCString() } });
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch, onClock: (ms) => heard.push(ms) });
  assert.equal(api.clockAhead, null);
  await api.probe();
  assert.equal(clockWords(api.clockAhead), null);
  off = 2 * 3600_000;
  await api.probe();
  assert.match(clockWords(api.clockAhead).title, /about 2 hours fast/);
  assert.equal(heard.length, 2);
  await api.probe();
  assert.equal(heard.length, 2);
  assert.match(clockWords(-5 * 60_000).title, /about 5 minutes slow/);
  assert.match(clockWords(-26 * 3600_000).title, /about 1 day slow/);
  assert.equal(clockWords(2 * 60_000), null);
  assert.equal(clockWords(null), null);
});

test('An answer without a date, or a slow one, says nothing about the clock', async () => {
  const api = new ApiStore({ baseUrl: 'http://server.test', packageDocument, fetch: async () => new Response('{}') });
  await api.probe();
  assert.equal(api.clockAhead, null);
});

test('Entries of a closed shift move to an open one with their own date and a note, and so does what builds on them', async () => {
  const closed = { status: 'conflict', message: 'This shift is closed. Open a shift first.' };
  const sale = { op: 'create', id: 's', contentType: 'sale', data: { Shift: 'old', BusinessDate: '2026-07-06', Note: 'No bag.' } };
  const line = { op: 'create', id: 'l', contentType: 'saleLine', data: { Sale: 's' } };
  const done = { op: 'transition', id: 's', transition: 'Complete', data: { Shift: 'old', BusinessDate: '2026-07-06' } };
  const pay = { op: 'create', id: 'p', contentType: 'payment', data: { Shift: 'old', BusinessDate: '2026-07-06' } };
  const at = '2026-07-06T04:00:00Z';
  const user = { name: 'Joy' };
  const items = [
    { key: 'a', at, user, ...closed, steps: [sale, line, done] },
    { key: 'b', at, user, status: 'blocked', message: null, steps: [pay] },
    { key: 'c', at, user, ...closed, steps: [{ ...pay, id: 'q', data: { Shift: 'another' } }] },
  ];
  const sent = [];
  const store = {
    definition: (type) => ({ fields: type === 'saleLine' ? [] : [{ name: 'Note' }] }),
    queue: () => items,
    revise: async (key, change) => {
      const [item] = items.splice(items.findIndex((one) => one.key === key), 1);
      sent.push(change(item.steps));
      Object.assign(items.find((one) => one.key === 'b') ?? {}, closed);
    },
  };
  assert.equal(closedShiftOf(items[0]), 'old');
  assert.equal(closedShiftOf(items[1]), null);
  assert.equal(await moveToShift(store, { from: 'old', to: 'new', reason: 'Counted late.' }), 2);
  assert.equal(items.length, 1);
  const [[newSale, newLine, newDone], [newPay]] = sent;
  assert.deepEqual([newSale.data.Shift, newDone.data.Shift, newPay.data.Shift], ['new', 'new', 'new']);
  assert.deepEqual([newSale.data.BusinessDate, newPay.data.BusinessDate], ['2026-07-06', '2026-07-06']);
  assert.match(newSale.data.Note, /^No bag\. Entered by Joy on .*12:00 PM without internet\. That shift was closed before it was sent\. Counted late\.$/);
  assert.match(newPay.data.Note, /^Entered by Joy/);
  assert.deepEqual([newLine.data, newDone.data.Note], [{ Sale: 's' }, undefined]);
});
