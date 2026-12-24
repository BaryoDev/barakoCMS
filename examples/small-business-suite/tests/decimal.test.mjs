import assert from 'node:assert/strict';
import { test } from 'node:test';
import { dec, Dec, DecimalError, decFromBinary } from '../web/engine/decimal.mjs';

const LARGEST = '79228162514264337593543950335';

function equalEach(rows, count, work) {
  assert.equal(rows.length, count);
  for (const [expected, ...input] of rows) assert.equal(String(work(...input)), expected, input.join(' '));
}

const refused = code => error => error instanceof DecimalError && error.code === code;

test('a number is read as its shortest decimal text', () => {
  equalEach([
    ['0.1', 0.1], ['0.30000000000000004', 0.1 + 0.2], ['1234.56', 1234.56], ['0', -0], ['0.0000001', 1e-7],
    ['1000000000000000000000', 1e21], ['-2.5', -2.5], ['12', 12n],
  ], 8, dec);
});

test('text keeps its places', () => {
  equalEach([['1.50', '1.50'], ['-0.05', '-.05'], ['7', '7.'], ['1500', '1.5e3'], ['0.00', '-0.00'], ['3', ' 3 ']], 6, dec);
});

test('what is not an amount is refused', () => {
  const inputs = [NaN, Infinity, -Infinity, '', '.', 'abc', '1,000', '1 2', '--1', null, undefined, {}, true];
  assert.equal(inputs.length, 13);
  for (const input of inputs) assert.throws(() => dec(input), refused('not-a-number'), String(input));
  assert.throws(() => dec(NaN), /NaN is not an amount/);
});

test('sums and products are exact', () => {
  assert.equal(String(dec(0.1).add(0.2)), '0.3');
  assert.equal(String(dec('1.50').sub('0.5')), '1.00');
  assert.equal(String(dec('1.10').mul('2.5')), '2.750');
  assert.equal(String(dec(4.35).mul(100)), '435.00');
});

test('division carries 28 to 29 digits, the last one rounded half to even', () => {
  equalEach([
    ['0.3333333333333333333333333333', 1, 3], ['0.6666666666666666666666666667', 2, 3], ['-0.6666666666666666666666666667', -2, 3],
    ['892.8571428571428571428571429', 1000, 1.12], ['2.0', '3.00', '1.5'], ['0.125', 1, 8], ['10000', 100, 0.01],
    ['0.0000000000000000000000000002', '0.0000000000000000000000000003', 2], ['0', '0.0000000000000000000000000001', 2],
  ], 9, (a, b) => dec(a).div(b));
  assert.throws(() => dec(1).div('0.00'), refused('division-by-zero'));
});

test('a result past 96 bits loses places before it is refused', () => {
  equalEach([
    [LARGEST, LARGEST, '0.4'], ['12345678901234567890123456789', '12345678901234567890123456788', '1.4'],
  ], 2, (a, b) => dec(a).add(b));
  assert.throws(() => dec(LARGEST).add(1), refused('overflow'));
  assert.throws(() => dec(LARGEST).mul(-2), refused('overflow'));
  assert.throws(() => dec(LARGEST).div('0.5'), refused('overflow'));
  assert.throws(() => dec('1e29'), refused('overflow'));
  assert.throws(() => dec('1e999999999'), refused('overflow'));
  assert.ok(dec('1e-999999999').isZero());
});

test('round goes half away from zero and adds no places', () => {
  equalEach([
    ['1.01', '1.005', 2], ['-1.01', '-1.005', 2], ['3', '2.5', 0], ['-3', '-2.5', 0], ['1.5', '1.5', 2],
    ['2.00', '1.999', 2], ['0.00', '0.0049', 2], ['0.01', '0.005', 2],
  ], 8, (n, places) => dec(n).round(places));
  for (const places of [-1, 1.5, 29, NaN]) assert.throws(() => dec(1).round(places), RangeError);
});

test('floor and ceiling', () => {
  equalEach([['1', 1.9], ['-2', -1.1], ['3', '3.00'], ['-1', '-0.5']], 4, n => dec(n).floor());
  equalEach([['2', 1.1], ['-1', -1.9], ['3', '3.00'], ['0', '-0.5']], 4, n => dec(n).ceiling());
});

test('toFixed pads and rounds', () => {
  equalEach([['1.50', 1.5, 2], ['1235', 1234.5, 0], ['0.00', -0.001, 2], ['-0.01', -0.005, 2], ['7.000', 7, 3]], 5, (n, p) => dec(n).toFixed(p));
});

test('comparison ignores trailing zeros', () => {
  assert.equal(dec('1.50').cmp(1.5), 0);
  assert.ok(dec('1.50').eq('1.5'));
  assert.equal(dec(-1).cmp(1), -1);
  assert.equal(dec(2).cmp('1.99'), 1);
  assert.equal(String(dec(3).min('1.5', 2)), '1.5');
  assert.equal(String(dec(3).max('3.00', 2)), '3');
  assert.ok(dec('0.00').isZero() && !dec('0.01').isZero());
});

test('neg and abs', () => {
  equalEach([['-1.50', '1.50'], ['1.50', '-1.50'], ['0.00', '0.00']], 3, n => dec(n).neg());
  equalEach([['1.50', '-1.50'], ['2', 2]], 2, n => dec(n).abs());
});

test('a Dec becomes a plain number in JSON and cannot be changed', () => {
  const amount = dec('1.50');
  assert.equal(JSON.stringify({ amount }), '{"amount":1.5}');
  assert.equal(amount.toNumber(), 1.5);
  assert.throws(() => { amount.coef = 0n; }, TypeError);
  assert.ok(amount instanceof Dec && dec(amount) === amount);
});

test('a binary fraction is cut to 15 digits, as a .NET cast does', () => {
  equalEach([['0.333333333333333', 1 / 3], ['45.5', 45.5], ['-0.0166666666666667', -1 / 60], ['0', 0], ['3652058', 3652058]], 5, decFromBinary);
});
