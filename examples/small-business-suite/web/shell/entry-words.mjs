// What was typed in an entry, in words: every line and every field, with names in the place of ids. When the server refuses an entry that was made
// without internet, this is all that is left of it, and somebody has to type it again from here or from paper.
import { dec } from '../engine/decimal.mjs';
import { money, qty } from './numbers.mjs';
import { isDay, showDate, showTime } from './dates.mjs';

const UUID = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
// Entries the commands add by themselves. What they hold is on the entry a person made, or is worked out from it.
const OWN_TYPES = ['turn', 'stockLevel', 'reservation', 'roomUse', 'auditNote', 'basicGoodsUse'];
// Fields that nobody types: the commands and the server fill them, and do so again when the entry is typed anew.
const NOT_TYPED = new Set([
  'Key', 'Seq', 'CreditSeq', 'LineNo', 'Place', 'Sort', 'Tenders', 'After', 'Period', 'Week', 'ClerkDay', 'ClerkTurn', 'EnteredBy', 'ClosedBy', 'SourceId', 'SourceKey', 'TimeKey',
  'MadeOn', 'EnteredOn', 'EndedOn', 'LeftOn', 'At', 'OpenedAt', 'ClosedAt', 'PaidAt', 'CompletedAt', 'VoidedAt', 'VoidedBy', 'TaxSetting', 'MethodKind', 'Factor',
  'Level', 'StockQty', 'LevelValue', 'CostFix', 'StockAfter', 'ValueAfter', 'StockSeq', 'BilledBack', 'VatBack', 'ExemptBack', 'DiscountBack', 'BasicCovered',
  'Approval', 'ReleaseApproval', 'VoidApproval', 'Promised', 'History', 'Report', 'ExpectedCash', 'ExpectedOther', 'OverShort', 'RoomTaken', 'Staying', 'BasedOn', 'UsualPrice',
]);
/** Typed on these types, though the same name is worked out on others. */
const TYPED = new Set(['itemUnit.Factor', 'itemPack.Factor', 'periodClose.Period']);
const NAMES = ['GuestName', 'CustomerName', 'Name', 'Title', 'Code', 'Number', 'Drawer', 'Description'];
const STANDS_FOR = ['Item', 'Room', 'Booking', 'Sale', 'Customer', 'Project'];

export const isTyped = (type, field) => !field.computed && !OWN_TYPES.includes(type) && (TYPED.has(`${type}.${field.name}`) || !NOT_TYPED.has(field.name));

const isBlank = (value) => value === null || value === undefined || value === '' || (Array.isArray(value) && value.length === 0);
const isCreate = (step) => step.op === 'create';
const apart = (name) => name.replace(/([a-z])([A-Z])/g, (_, before, after) => `${before} ${after.toLowerCase()}`);
const inside = (label) => (/^[A-Z]{2}/.test(label) ? label : label.charAt(0).toLowerCase() + label.slice(1));

function amountOf(value, { scale = 2 }) {
  const exact = qty(value);
  return scale > 2 && (exact.split('.')[1] ?? '').length > 2 ? exact : money(value);
}

/** Answers what a person needs to type these steps again, a line for each entry. leaveOut: fields not to tell, as ['customer.IdNumber']. */
export async function entryWords(store, steps, { leaveOut = [] } = {}) {
  const made = new Map(steps.filter(isCreate).map((step) => [step.id, step]));
  const known = new Map();
  const entryOf = (id) => {
    if (made.has(id)) return { type: made.get(id).contentType, data: made.get(id).data ?? {} };
    if (!known.has(id)) known.set(id, Promise.resolve(store.get(id)).catch(() => null));
    return known.get(id);
  };
  const nameOf = async (id, more = true) => {
    const { data } = (await entryOf(id)) ?? {};
    if (!data) return null;
    const person = [data.FirstName, data.LastName].filter(Boolean).join(' ');
    const other = STANDS_FOR.map((name) => data[name]).find(Boolean);
    return person || NAMES.map((name) => data[name]).find((name) => !isBlank(name)) || (more && other ? nameOf(other, false) : null);
  };

  const wordsOf = async (value) => {
    if (typeof value === 'string') return UUID.test(value) ? nameOf(value) : isDay(value) ? showDate(value) : value;
    if (typeof value === 'number') return qty(value);
    if (typeof value === 'boolean') return value ? 'yes' : 'no';
    if (Array.isArray(value)) return (await Promise.all(value.map(wordsOf))).filter(Boolean).join('; ');
    const parts = await Promise.all(Object.entries(value).filter(([, one]) => !isBlank(one)).map(async ([name, one]) => [name, await wordsOf(one)]));
    // A counted drawer is written as { 500: 3 }.
    return parts.filter(([, words]) => words).map(([name, words]) => (Number.isNaN(Number(name)) ? `${inside(apart(name))} ${words}` : `${words} x ${name}`)).join(', ');
  };
  const shown = async (field, value) => {
    if (field.type === 'reference') return (await nameOf(value)) ?? (made.has(value) ? null : 'not known on this device');
    if (field.type === 'money') return amountOf(value, field);
    if (field.type === 'datetime') return showTime(value);
    if (field.type === 'choice') return field.options?.find((option) => option.value === value)?.label ?? value;
    if (field.type === 'decimal' && field.name.endsWith('Rate')) return `${qty(dec(value).mul(100))}%`;
    return wordsOf(value);
  };

  const fieldsOf = (type, data) => {
    // What a line repeats of the entry it belongs to is told once.
    const above = Object.values(data).map((value) => made.get(value)).filter((step) => step && step.data !== data && !OWN_TYPES.includes(step.contentType)).map((step) => step.data ?? {});
    return (type?.fields ?? []).filter((field) => isTyped(type.name, field) && !isBlank(data[field.name])
      && !leaveOut.includes(`${type.name}.${field.name}`) && !above.some((one) => one[field.name] === data[field.name]));
  };
  const told = async (type, data) => {
    const all = await Promise.all(fieldsOf(type, data).map(async (field) => [inside(field.displayName ?? field.name), await shown(field, data[field.name])]));
    return all.filter(([, words]) => !isBlank(words)).map((one) => one.join(' '));
  };
  // The quantity of a stock movement was typed, but it is on the stock level that the movement changes.
  const moves = steps.filter((step) => step.op === 'transition' && !isBlank(step.data?.MoveQty));
  const movedBy = ({ id, contentType }) => {
    if (contentType !== 'stockMove') return [];
    const settled = steps.findIndex((step) => step.op === 'transition' && step.data?.Line === id);
    const move = steps.slice(0, settled).reverse().find((step) => step.id === steps[settled].id && moves.includes(step));
    return move ? [`${inside(apart(move.transition))} ${qty(move.data.MoveQty)}`, ...(isBlank(move.data.GivenValue) ? [] : [`worth ${money(move.data.GivenValue)}`])] : [];
  };

  const lineOf = async (step) => {
    const name = isCreate(step) ? step.contentType : (await entryOf(step.id))?.type;
    if (OWN_TYPES.includes(name)) return null;
    const type = name && store.definition(name);
    const facts = [...await told(type && { name, ...type }, step.data ?? {}), ...movedBy(step)];
    const title = type?.displayName ?? name ?? 'Entry';
    if (isCreate(step)) return facts.length ? `${title}: ${facts.join(', ')}` : null;
    if (made.has(step.id) && facts.length === 0) return null;
    return [`${[title, await nameOf(step.id)].filter(Boolean).join(' ')}: ${inside(apart(step.transition))}`, ...facts].join(', ');
  };
  return (await Promise.all(steps.map(lineOf))).filter(Boolean);
}
