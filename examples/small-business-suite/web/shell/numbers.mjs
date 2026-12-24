import { dec } from '../engine/decimal.mjs';

const PLAIN = /^\d*(\.\d*)?$/;
const GROUPED = /^\d{1,3}(,\d{3})+(\.\d*)?$/;

// A comma is taken only as a thousands mark in the right place: reading "1,50" as 150 would be worse than asking again.
export function parseNumber(text, { places = 2, allowNegative = false } = {}) {
  let raw = String(text ?? '').trim().replace(/^php\s*/i, '');
  if (raw === '') return { empty: true, value: '' };
  const negative = raw.startsWith('-');
  if (negative) raw = raw.slice(1).trim();
  raw = raw.replace(/^php\s*/i, '');
  if (!/\d/.test(raw) || !(PLAIN.test(raw) || GROUPED.test(raw))) return { error: 'unreadable' };
  const [whole, part = ''] = raw.replace(/,/g, '').split('.');
  if (part.length > places) return { error: 'places' };
  const digits = whole.replace(/^0+(?=\d)/, '') || '0';
  if (digits.length > 15) return { error: 'long' };
  const zero = /^0*$/.test(digits + part);
  if (negative && !allowNegative && !zero) return { error: 'negative' };
  return { value: `${negative && !zero ? '-' : ''}${digits}${part ? `.${part}` : ''}` };
}

export function parseMoney(text, options = {}) {
  const parsed = parseNumber(text, { ...options, places: 2 });
  return parsed.value ? { value: dec(parsed.value).toFixed(2) } : parsed;
}
export const parseQuantity = (text, options = {}) => parseNumber(text, { places: 3, ...options });

function check(text, options, parse, words) {
  const parsed = parse(text, options);
  if (parsed.empty) return options.required ? words.missing : '';
  if (parsed.error) return words[parsed.error];
  const value = dec(parsed.value);
  if (options.min !== undefined && value.cmp(dec(options.min)) < 0) {
    return dec(options.min).isZero() ? words.negative : `This must be ${words.show(options.min)} or more.`;
  }
  if (options.max !== undefined && value.cmp(dec(options.max)) > 0) return `This can be ${words.show(options.max)} at most.`;
  return '';
}

export const checkMoney = (text, options = {}) => check(text, options, parseMoney, {
  missing: 'Type an amount.',
  unreadable: 'Type an amount such as 1250 or 1,250.50.',
  places: 'Use two digits at most after the point.',
  negative: 'This cannot be below zero.',
  long: 'This amount is too long.',
  show: (x) => money(x),
});

export const checkQuantity = (text, options = {}) => {
  const places = options.places ?? 3;
  return check(text, options, parseQuantity, {
    missing: 'Type a quantity.',
    unreadable: 'Type a number such as 2 or 1.5.',
    places: places === 0 ? 'Use whole numbers only.' : `Use ${places} digits at most after the point.`,
    negative: 'This cannot be below zero.',
    long: 'This number is too long.',
    show: (x) => qty(x),
  });
};

function group(text) {
  const [whole, part] = text.split('.');
  const sign = whole.startsWith('-') ? '-' : '';
  const grouped = whole.replace('-', '').replace(/\B(?=(\d{3})+$)/g, ',');
  return `${sign}${grouped}${part ? `.${part}` : ''}`;
}

const blank = (x) => x === null || x === undefined || x === '';

export function money(x, { currency = false } = {}) {
  if (blank(x)) return '';
  const text = group(dec(x).toFixed(2));
  if (!currency) return text;
  const code = currency === true ? 'PHP' : currency;
  return text.startsWith('-') ? `-${code} ${text.slice(1)}` : `${code} ${text}`;
}

export function qty(x) {
  if (blank(x)) return '';
  const text = dec(x).toString();
  return group(text.includes('.') ? text.replace(/\.?0+$/, '') : text);
}

export const sum = (list) => list.reduce((total, x) => (blank(x) ? total : total.add(dec(x))), dec(0));
