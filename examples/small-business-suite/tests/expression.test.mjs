import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { Dec } from '../web/engine/decimal.mjs';
import { compile, ExpressionError, LIMITS, Moment, toStored } from '../web/engine/expression.mjs';

const fixture = JSON.parse(readFileSync(new URL('./fixtures/expression-parity.json', import.meta.url), 'utf8'));
const CASES = 1268;

function shown(value) {
  if (value === null) return null;
  if (value instanceof Dec) return `number ${value}`;
  if (value instanceof Moment) return `date ${value.toIso()}`;
  return `${typeof value === 'string' ? 'text' : 'bool'} ${value}`;
}

const at = ({ rule, position }) => `${rule}@${position}`;

function answer(entry, types) {
  let compiled;
  try {
    compiled = compile(entry.formula, { types, refuseClock: entry.refuseClock });
  } catch (error) {
    if (!(error instanceof ExpressionError)) throw error;
    return { errors: error.errors.map(at) };
  }

  const filled = Object.entries(entry.fill ?? {}).map(([name, length]) => [name, 'x'.repeat(length)]);
  const clock = { now: entry.now ?? '2026-11-27T10:30:00Z', timeZone: entry.timeZone };
  const { value, note } = compiled.run({ ...entry.data, ...Object.fromEntries(filled) }, clock);
  const result = { value: shown(value) };
  if (note) result.note = at(note);
  if (entry.store) {
    const stored = toStored(value, entry.store);
    result.stored = stored instanceof Dec ? String(stored) : stored;
  }
  return result;
}

const recorded = ({ errors, value, note, stored }) =>
  (errors ? { errors } : { value, ...(note !== undefined && { note }), ...(stored !== undefined && { stored }) });

test('every recorded server answer is reproduced', () => {
  assert.equal(fixture.cases.length, CASES);
  const differ = fixture.cases.filter(entry => {
    try {
      assert.deepEqual(answer(entry, fixture.schema), recorded(entry));
      return false;
    } catch {
      return true;
    }
  });
  assert.deepEqual(differ.map(entry => ({ formula: entry.formula, got: answer(entry, fixture.schema), want: recorded(entry) })), []);
});

test('the recorded answers cover values, notes and every rule a formula can meet', () => {
  const rules = new Set(fixture.cases.flatMap(({ errors = [], note }) => [...errors, note]).filter(Boolean).map(text => text.split('@')[0]));
  assert.deepEqual([...rules].sort(), [
    'ambiguous-name', 'argument-range', 'arity', 'bad-date', 'bad-number', 'bad-string', 'clock-function', 'depth-limit',
    'division-by-zero', 'empty', 'exponent', 'format-pattern', 'member-access', 'node-limit', 'overflow', 'source-too-long',
    'step-budget', 'syntax', 'text-too-long', 'type-mismatch', 'unexpected-character', 'unknown-function', 'unknown-name',
  ]);
});

test('money formulas give the same answers when no types are given', () => {
  const money = fixture.cases.filter(entry => entry.group === 'money');
  assert.equal(money.length, 320);
  for (const entry of money) assert.deepEqual(answer(entry, null), recorded(entry), entry.formula);
});

test('without types, a field gets its type from how the formula uses it', () => {
  const stay = { checkin: '2026-11-26T14:00:00Z', CheckOut: '2026-11-28', Deposit: '1,500.00', Guest: 'Ana' };
  assert.equal(String(compile('days(CheckIn, checkout)').evaluate(stay)), '1.41666666666667');
  assert.equal(String(compile('coalesce(Deposit, 0) + 1').evaluate(stay)), '1501.00');
  assert.equal(compile('format(CheckOut, "d MMM yyyy")').evaluate(stay), '28 Nov 2026');
  assert.equal(compile('concat(CheckIn, "|", format(CheckIn, "yyyy"))').evaluate(stay), '2026-11-26T14:00:00|2026');
  assert.equal(compile('iif(isblank(Guest), "none", Guest)').evaluate(stay), 'Ana');
  assert.throws(() => compile('upper(Guest) = "A" and Guest > 1'), { rule: 'type-mismatch', position: 29 });
});

test('without types, two values of different kinds compare to null with a note', () => {
  const { value, note } = compile('A < B').run({ A: 1, B: 'x' });
  assert.equal(value, null);
  assert.deepEqual([note.rule, note.position], ['value-type', 2]);
});

test('reads lists each field once as first written, and system names apart', () => {
  const formula = compile('concat(Qty * price, iif(qty > 1, data.Status, status))');
  assert.deepEqual(formula.reads, ['Qty', 'price', 'Status']);
  assert.deepEqual(formula.systemReads, ['status']);
  assert.deepEqual(compile('1 + 1').reads, []);
});

test('system names read the entry and not its data', () => {
  const formula = compile('concat(status, "/", format(createdAt, "yyyy-MM-dd"), "/", id)');
  const entry = { id: '7', status: 'Published', createdAt: '2026-11-22T03:00:00Z' };
  assert.equal(formula.evaluate({ status: 'no' }, { entry }), 'Published/2026-11-22/7');
  assert.equal(formula.evaluate({ status: 'no' }), '//');
});

test('the clock is the one given, in the time zone given', () => {
  const formula = compile('concat(today(), "|", now())');
  const now = new Date('2026-11-27T20:30:00Z');
  assert.equal(formula.evaluate({}, { now, timeZone: 'Asia/Manila' }), '2026-11-28|2026-11-28T04:30:00');
  assert.equal(formula.evaluate({}, { now }), '2026-11-27|2026-11-27T20:30:00');
  assert.ok(formula.usesClock && !compile('1').usesClock);
  assert.throws(() => formula.evaluate({}), /needs \{ now \}/);
});

test('a refusal names the rule and position, never text from the formula', () => {
  assert.throws(() => compile('1 + upper("SECRET-VALUE", 1)'), error => {
    assert.ok(error instanceof ExpressionError);
    assert.deepEqual([error.rule, error.position, error.errors.length], ['arity', 4, 1]);
    assert.doesNotMatch(error.message, /SECRET/);
    return true;
  });
  for (const source of [undefined, null, 5]) assert.throws(() => compile(source), { rule: 'empty', position: 0 });
});

test('dates come back as a Moment that knows its stored forms', () => {
  const next = compile('addDays(CheckIn, 1)', { types: { CheckIn: 'datetime' } }).evaluate({ CheckIn: new Date('2026-02-28T06:00:00Z') });
  assert.ok(next instanceof Moment);
  assert.equal(String(next), '2026-03-01T06:00:00');
  assert.equal(toStored(next, { type: 'date' }), '2026-03-01');
  assert.equal(toStored(next, { type: 'datetime' }), '2026-03-01T06:00:00Z');
  assert.equal(JSON.stringify([next, next.startOfDay()]), '["2026-03-01T06:00:00Z","2026-03-01"]');
});

test('one compiled formula can run many times', () => {
  const formula = compile('replace(Note, "a", "bb")');
  const results = Array.from({ length: 50 }, () => formula.evaluate({ Note: 'a'.repeat(LIMITS.text / 2) }));
  assert.equal(results.length, 50);
  assert.ok(results.every(text => text.length === LIMITS.text));
});
