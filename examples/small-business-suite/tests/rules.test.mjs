import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { checkRules, evaluateRules, UnsupportedRule } from '../web/engine/rules.mjs';
import { dec } from '../web/engine/decimal.mjs';
import { LocalStore } from '../web/engine/local-store.mjs';
import { probePackage, probeSequence } from './fixtures/rule-probes.mjs';

// What a real server answered: node tools/compare-with-server.mjs --probes --record tests/fixtures/rule-answers.json
const recorded = JSON.parse(readFileSync(new URL('./fixtures/rule-answers.json', import.meta.url), 'utf8'));

const NOW = new Date('2026-12-24T16:30:00Z');
const PERSON = '11111111-1111-4111-8111-111111111111';
const [ROOM, SHIFT] = ['aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'];
const STORED = [
  { id: ROOM, type: 'room', state: null, data: { Code: '101', Rate: dec('1000.10') } },
  { id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', type: 'room', state: null, data: { Code: '102', Rate: dec('99.90') } },
  { id: SHIFT, type: 'shift', state: 'Open', data: { Drawer: 'Front', Tags: ['Red', 'Blue'], Lines: [{ Amount: 1.1 }, { Amount: 2.2 }] } },
  { id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd', type: 'shift', state: 'Closed', data: { Drawer: 'Bar', Lines: [{ Amount: 5 }] } },
];
const entries = {
  ofType: (type) => STORED.filter((entry) => entry.type === type.toLowerCase()),
  get: (id) => STORED.find((entry) => entry.id === id) ?? null,
  initialState: (type) => (type === 'shift' ? 'Open' : null),
};
const LINES = [{ Sku: 'A1', Qty: 2, Price: 10.5 }, { Sku: 'B2', Qty: 1, Price: 99.99 }];

/** Runs one rule on a save of some data and gives the outcome. */
const run = (rule, data = {}, context = {}) => evaluateRules([{ name: 'rule', when: 'Save', message: 'No.', ...rule }], context.when ?? 'Save', {
  type: 'sale', id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee', data, existing: null, transition: null, fromState: null, userId: PERSON, now: NOW, siteTimeZone: 'UTC', entries, ...context,
});
const holds = (condition, data, context) => run({ all: [condition] }, data, context).passed;
const says = (message, data, context) => run({ message, all: [{ kind: 'count', contentType: 'nothing', op: 'eq', value: '1' }] }, data, context).message;

test('Every template reads as the server read it', async () => {
  let now;
  const store = new LocalStore(probePackage(), { user: { id: PERSON, name: 'olivia', roles: ['Owner'] }, clock: () => now });
  const templates = [...probeSequence()].filter((item) => item.steps[0].contentType.startsWith('say'));
  assert.ok(templates.length > 90);
  for (const { name, steps } of templates) {
    const { at, message } = recorded.templates[name];
    now = new Date(at);
    const said = await store.batch(steps).then(() => null, (error) => error.message);
    assert.equal(said.replace(PERSON, '$PERSON'), message.replace(/[0-9a-f-]{36}/, '$PERSON'), name);
  }
});

test('Every comparison of two texts comes out as on the server', async () => {
  const store = new LocalStore(probePackage(), { user: { id: PERSON, name: 'olivia', roles: ['Owner'] } });
  const comparisons = [...probeSequence()].filter((item) => item.steps[0].contentType.startsWith('op'));
  assert.equal(comparisons.length, recorded.passed.length + recorded.refused);
  const passed = [];
  for (const { steps } of comparisons) {
    const [{ contentType, data }] = steps;
    if (await store.batch(steps).then(() => true, () => false)) passed.push([contentType.slice(2), data.Left, data.Right]);
  }
  assert.deepEqual(passed, recorded.passed);
});

test('Amounts add up exactly in a template', () => {
  assert.equal(says('{{= 0.1 + 0.2 }}'), '0.3');
  assert.equal(says('{{= sum(Lines.Price) }}', { Lines: LINES }), '110.49');
});

test('An amount that cannot be worked out refuses the rule instead of letting it pass', () => {
  for (const template of ['{{= 1 / 0 }}', '{{= Word * 2 }}', '{{= (1 }}', '{{= nothing(1) }}']) {
    const outcome = run({ all: [{ kind: 'field', field: 'A', op: 'eq', value: template }] }, { A: '', Word: 'abc' });
    assert.equal(outcome.passed, false, template);
    assert.match(outcome.message, /^Rule 'rule':/, template);
  }
});

test('Today is the day in the zone of the rule', () => {
  assert.equal(says('$TODAY'), '2026-12-24');
  assert.equal(run({ timeZone: 'Asia/Manila', message: '$TODAY', all: [{ kind: 'field', field: 'A', op: 'notEmpty' }] }).message, '2026-12-25');
  assert.match(run({ timeZone: 'Mars/Base', all: [] }).message, /Time zone 'Mars\/Base' is not known/);
});

test('Length, pattern and itemCount look at the entry itself', () => {
  assert.equal(holds({ kind: 'length', field: 'Note', op: 'gte', value: '5' }, { Note: 'abcde' }), true);
  assert.equal(holds({ kind: 'length', field: 'Note', op: 'gte', value: '5' }, {}), false);
  assert.equal(holds({ kind: 'pattern', field: 'Code', value: '^[A-Z]{2}$' }, { Code: 'AB' }), true);
  assert.equal(holds({ kind: 'pattern', field: 'Code', value: '^[A-Z]{2}$' }, { Code: 'AB1' }), false);
  assert.equal(holds({ kind: 'pattern', field: 'Code', value: '^[A-Z]{2}$' }, {}), true);
  assert.equal(holds({ kind: 'itemCount', field: 'Lines', op: 'eq', value: '2' }, { Lines: LINES }), true);
  assert.equal(holds({ kind: 'itemCount', field: 'Lines', op: 'eq', value: '2' }, { Lines: [] }), false);
});

test('Each checks every line, sees the entry around it, and may say which line failed', () => {
  const within = { kind: 'each', field: 'Lines', each: [{ kind: 'field', field: 'Qty', op: 'lte', value: '{{parent.Most}}', message: '{{Sku}} is more than {{parent.Most}}.' }] };
  assert.equal(holds(within, { Lines: LINES, Most: 2 }), true);
  assert.equal(run({ all: [within] }, { Lines: LINES, Most: 1 }).message, 'A1 is more than 1.');
  assert.equal(holds({ kind: 'each', field: 'Lines', each: [{ kind: 'field', field: 'Sku', op: 'notEmpty' }] }, { Lines: [] }), true);
});

test('Count, sum and related read the other entries, by field and by state', () => {
  assert.equal(holds({ kind: 'count', contentType: 'shift', op: 'eq', value: '2' }), true);
  assert.equal(holds({ kind: 'count', contentType: 'shift', state: 'Open', op: 'eq', value: '1' }), true);
  assert.equal(holds({ kind: 'sum', contentType: 'room', sum: 'Rate', op: 'eq', value: '1100' }), false, 'eq compares the text 1100.00');
  assert.equal(holds({ kind: 'sum', contentType: 'room', sum: 'Rate', op: 'gte', value: '1100' }), true);
  assert.equal(holds({ kind: 'sum', contentType: 'shift', sum: 'Lines.Amount', op: 'gt', value: '8.2' }), true);
  assert.equal(holds({ kind: 'sum', contentType: 'shift', where: 'Drawer={{D}}', sum: 'Lines.Amount', op: 'lte', value: '3.3' }, { D: 'front' }), true);
  assert.equal(holds({ kind: 'related', contentType: 'shift', where: 'Drawer=Front', state: 'Open' }), true);
  assert.equal(holds({ kind: 'related', contentType: 'shift', where: 'Drawer=Bar', state: 'Open' }), false);
  assert.match(run({ all: [{ kind: 'related', contentType: 'shift', where: 'Dra wer=Bar' }] }).message, /not a valid field name/);
});

test('A ref reads one entry, and one that is missing or of another type counts as empty', () => {
  const state = (ref, contentType = 'shift') => holds({ kind: 'state', ref, contentType, op: 'eq', value: 'Open' }, { Shift: SHIFT, Room: ROOM });
  assert.deepEqual([state('{{Shift}}'), state('{{Shift}}', 'room'), state('{{Missing}}'), state('not an id')], [true, false, false, false]);
  assert.equal(holds({ kind: 'field', ref: '{{Room}}', field: 'Rate', op: 'gte', value: '1000.1' }, { Room: ROOM }), true);
  assert.equal(holds({ kind: 'related', ref: '{{Room}}', contentType: 'room' }, { Room: ROOM }), true);
});

test('Changed and stored compare with the entry before the change', () => {
  const existing = { data: { Qty: 2, Note: 'a' }, state: 'Open' };
  assert.equal(holds({ kind: 'changed', field: 'Qty' }, { Qty: 3 }, { existing }), true);
  assert.equal(holds({ kind: 'changed', field: 'Qty' }, { Qty: 2 }, { existing }), false);
  assert.equal(holds({ kind: 'changed', field: 'Qty' }, { Qty: 2 }), true);
  assert.equal(holds({ kind: 'stored', field: 'Qty', op: 'lt', value: '{{Qty}}' }, { Qty: 3 }, { existing }), true);
  assert.equal(holds({ kind: 'state', op: 'eq', value: 'Open' }, {}, { existing }), true);
});

test('Member, covers, distinct and unique compare lists of values', () => {
  const tags = { ref: '{{Shift}}', contentType: 'shift', of: 'Tags' };
  assert.equal(holds({ kind: 'member', field: 'Tag', ...tags }, { Tag: 'red', Shift: SHIFT }), true);
  assert.equal(holds({ kind: 'member', field: 'Tag', ...tags }, { Tag: 'Green', Shift: SHIFT }), false);
  assert.equal(holds({ kind: 'member', field: 'Tag', also: 'Green', ...tags }, { Tag: 'Green', Shift: SHIFT }), true);
  assert.equal(holds({ kind: 'covers', field: 'Mine', ...tags }, { Mine: ['Red', 'Blue', 'Green'], Shift: SHIFT }), true);
  assert.equal(holds({ kind: 'covers', field: 'Mine', ...tags }, { Mine: ['Red'], Shift: SHIFT }), false);
  assert.equal(holds({ kind: 'distinct', field: 'Lines.Sku' }, { Lines: LINES }), true);
  assert.equal(holds({ kind: 'distinct', field: 'Words', normalise: ['trim'] }, { Words: ['one', ' ONE '] }), false);
  assert.equal(holds({ kind: 'unique', field: 'Code' }, { Code: '101' }, { type: 'room' }), false);
  assert.equal(holds({ kind: 'unique', field: 'Code' }, { Code: '103' }, { type: 'room' }), true);
  assert.equal(holds({ kind: 'unique', field: 'Code' }, { Code: '101' }, { type: 'room', id: ROOM }), true);
});

test('A guard that does not hold skips the rule, and negate turns a condition around', () => {
  const guard = { kind: 'field', field: 'Kind', op: 'eq', value: 'Refund' };
  const never = { kind: 'field', field: 'Kind', op: 'empty' };
  assert.equal(run({ if: [guard], all: [never] }, { Kind: 'Payment' }).passed, true);
  assert.equal(run({ if: [guard], all: [never] }, { Kind: 'Refund' }).passed, false);
  assert.equal(run({ if: [{ ...guard, negate: true }], all: [never] }, { Kind: 'Payment' }).passed, false);
  assert.equal(holds({ ...guard, negate: true }, { Kind: 'Payment' }), true);
  assert.equal(holds({ ...never, if: [guard] }, { Kind: 'Payment' }), true);
  assert.equal(holds({ ...never, if: [guard], negate: true }, { Kind: 'Payment' }), true);
});

test('A let is worked out once and can be used by the next one, the conditions and the message', () => {
  const rule = {
    let: [{ kind: 'sum', contentType: 'room', sum: 'Rate', as: 'all' }, { kind: 'value', value: '{{= let.all - Paid }}', as: 'left' }],
    all: [{ kind: 'field', field: 'let.left', op: 'lte', value: '0' }], message: '{{let.left}} of {{let.all}} is left.',
  };
  assert.equal(run(rule, { Paid: 100 }).message, '1000.00 of 1100.00 is left.');
  assert.equal(run(rule, { Paid: 1100 }).passed, true);
});

test('A rule runs on its own moment, transition and state, and what it sets is seen by the next', () => {
  const no = { all: [{ kind: 'field', field: 'Missing', op: 'notEmpty' }] };
  const closing = { when: 'Transition', transition: 'Close', fromState: 'Open' };
  assert.equal(run(no, {}, { when: 'Transition', transition: 'Close' }).passed, true);
  assert.equal(run({ ...no, when: 'Transition', transition: 'Void' }, {}, closing).passed, true);
  assert.equal(run({ ...no, when: 'Transition', transition: 'close' }, {}, closing).passed, false);
  assert.equal(run({ ...no, when: 'Transition', inState: 'Closed' }, {}, closing).passed, true);
  const outcome = evaluateRules([
    { name: 'fill', when: 'Save', set: { By: '$CURRENT_USER', Day: '$TODAY' } },
    { name: 'check', when: 'Save', all: [{ kind: 'field', field: 'Day', op: 'eq', value: '$TODAY' }], message: 'No.' },
  ], 'Save', { type: 'sale', id: ROOM, data: { Day: 'sent' }, existing: null, userId: PERSON, now: NOW, siteTimeZone: 'UTC', entries });
  assert.deepEqual(outcome, { passed: true, derived: { By: PERSON, Day: '2026-12-24' } });
});

test('What the browser cannot check is named before a package runs', () => {
  const problems = (rule) => checkRules({ rules: [{ name: 'odd', when: 'Save', ...rule }] });
  for (const [rule, about] of [
    [{ when: 'Delete' }, /Delete/], [{ all: [{ kind: 'stockLeft' }] }, /stockLeft/], [{ all: [{ kind: 'field', field: 'A', op: 'about' }] }, /about/],
    [{ all: [{ kind: 'field', field: 'A', lookup: { name: 'rate' } }] }, /lookup/], [{ message: '{{lookup.rate}}' }, /lookup/],
    [{ let: [{ kind: 'pattern', field: 'A', as: 'x' }] }, /pattern/], [{ all: [{ kind: 'each', field: 'L', each: [{ kind: 'odd' }] }] }, /odd/],
    [{ all: [{ kind: 'distinct', field: 'A', normalise: ['upper'] }] }, /upper/],
  ]) {
    const found = problems(rule);
    assert.equal(found.length, 1, JSON.stringify(rule));
    assert.match(found[0], about);
  }
  assert.deepEqual(problems({ all: [{ kind: 'field', field: 'A', op: 'eq', value: '1' }] }), []);
});

test('A text that .NET may or may not read as a date stops the rule instead of guessing', () => {
  assert.throws(() => holds({ kind: 'field', field: 'Day', op: 'gt', value: '24/12/2026' }, { Day: 'Dec 5, 2026' }), UnsupportedRule);
  assert.equal(holds({ kind: 'field', field: 'Day', op: 'gt', value: '2026-12-09' }, { Day: '2026-12-10' }), true);
});

test('A rule on a scan of more than five thousand entries is refused, as on the server', () => {
  const many = { ...entries, ofType: () => Array.from({ length: 5001 }, () => ({ data: {}, state: null })) };
  assert.match(run({ all: [{ kind: 'count', contentType: 'room', op: 'gte', value: '0' }] }, {}, { entries: many }).message, /over 5000 entries/);
});
