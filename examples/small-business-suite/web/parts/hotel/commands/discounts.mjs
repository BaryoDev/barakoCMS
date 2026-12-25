// Turns what the clerk chose into the discount fields of a line. The amounts are worked out by the line's own formulas.
import { countFrom, dec, fail, isBlank, numberFrom, orZero, stored, sumOf } from './common.mjs';
import { taxTable } from './tax.mjs';

const BY_LAW = new Set(['Senior', 'PWD', 'Athlete', 'SoloParent']);
const REMOVES_VAT = new Set(['Senior', 'PWD']);
const SHARED_ROOM = new Set(['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut']);
const WORDS = { Senior: 'senior', PWD: 'PWD', Athlete: 'athlete', SoloParent: 'solo parent', Promo: 'promo', Manual: 'agreed' };

// A party package and a hall are agreed as one price for a group, which the discount by law does not cover.
const OPEN_TO_LAW = new Set(['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Restaurant', 'Other']);

const USUAL_BY_LAW = new Set(['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Restaurant']);
const USUAL_OWN = new Set(['Room', 'Function']);

export const isByLaw = (kind) => BY_LAW.has(kind);

/** Why a charge gets no discount of this kind, in words, or ''. `item` is the entry of the item that was charged. */
export function noDiscountWhy(kind, line, item) {
  if (line.Sale) return 'charged at the till, so the discount is given there';
  if (line.Kind === 'Deduction') return 'a deduction takes no discount';
  if (!isByLaw(kind)) return '';
  if (item?.DiscountEligible === false) return `no ${discountWord(kind)} discount: the item is marked that way in Setup`;
  return OPEN_TO_LAW.has(line.Kind) ? '' : `no ${discountWord(kind)} discount: agreed as one price for a group`;
}

/** The charges a discount is meant for when nobody chooses: the stay for one by law, the rooms and the hall for one of the hotel's own. */
export const isUsual = (kind, line, item) => (isByLaw(kind) ? USUAL_BY_LAW : USUAL_OWN).has(line.Kind) && item?.DiscountEligible !== false && !noDiscountWhy(kind, line, item);
export const DISCOUNT_FIELDS = ['DiscountKind', 'DiscountRate', 'RemovesVat', 'People', 'Entitled', 'PercentOff', 'AmountOff', 'DiscountIds', 'DiscountNames', 'ApprovedBy'];

/** One discount, a list of them, or nothing, as a checked list with at most one by law and one of the hotel's own. */
export function discountsOf(input, { people = 1 } = {}) {
  const given = (Array.isArray(input) ? input : [input]).filter((d) => d && d.kind && d.kind !== 'None');
  const checked = given.map((d) => (isByLaw(d.kind) ? byLaw(d, people) : ownDiscount(d)));
  if (checked.length > 2 || (checked.length === 2 && isByLaw(checked[0].kind) === isByLaw(checked[1].kind))) {
    fail('Choose one senior, PWD or athlete discount and at most one promo.', 'discount');
  }
  return checked;
}

const textList = (value) => (Array.isArray(value) ? value : String(value ?? '').split(/[,;\n]/)).map((x) => String(x ?? '').trim()).filter(Boolean);

function byLaw(discount, sharing) {
  const people = countFrom(discount.people, 'discount', 'The number of people') ?? Math.max(1, sharing);
  const entitled = countFrom(discount.entitled, 'discount', 'The number of people entitled') ?? 1;
  if (people < 1 || entitled < 1) fail('At least one person must be entitled to this discount.', 'discount');
  if (entitled > people) fail('More people are entitled to the discount than are sharing.', 'discount');
  const ids = textList(discount.ids);
  if (ids.length < entitled) fail(`Write the ID number of each person who gets this discount: ${entitled} needed, ${ids.length} written.`, 'discount');
  const percent = numberFrom(discount.percentOff, 'discount', 'The percent');
  if (discount.kind === 'SoloParent' && !percent) fail('Write the percent the solo parent card gives.', 'discount');
  return { kind: discount.kind, people, entitled, ids, names: textList(discount.names), percent, approvedBy: discount.approvedBy };
}

function ownDiscount(discount) {
  if (!['Promo', 'Manual'].includes(discount.kind)) fail('Choose the kind of discount.', 'discount');
  const percent = numberFrom(discount.percentOff, 'discount', 'The percent');
  const amount = numberFrom(discount.amountOff, 'discount', 'The amount off');
  if (percent && (percent.cmp(0) < 0 || percent.cmp(100) > 0)) fail('The percent must be from 0 to 100.', 'discount');
  if (amount && amount.cmp(0) < 0) fail('The amount off cannot be below zero.', 'discount');
  if (!percent && !amount) fail('Write the percent, the amount, or both.', 'discount');
  return { kind: discount.kind, percent, amount, approvedBy: discount.approvedBy };
}

/** The size of a discount of the hotel's own, in the order it is taken off, or ''. */
export const sizeText = ({ percent, amount }) => [percent && !percent.isZero() && `${percent} percent`, amount && !amount.isZero() && `PHP ${amount.toFixed(2)} a charge`].filter(Boolean).join(', then ');

/** A card takes off the VAT that the charge itself has, whatever the rates of the business are by now. */
export const removesVat = (line) => REMOVES_VAT.has(line.DiscountKind) && orZero(line.VatRate).cmp(0) > 0;

/** The fields a line gets for one discount, or null when that kind of charge does not take it. */
export function discountFields(discount, { Kind: kind, VatRate }, setting) {
  if (kind === 'Deduction') return null;
  if (!isByLaw(discount.kind)) {
    if (!['Room', 'Function', 'Item', 'Package', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Restaurant', 'Other'].includes(kind)) return null;
    return {
      DiscountKind: discount.kind, PercentOff: discount.percent ? discount.percent.toNumber() : null,
      AmountOff: discount.amount ? stored(discount.amount) : null, ApprovedBy: discount.approvedBy,
    };
  }
  if (!OPEN_TO_LAW.has(kind)) return null;
  const whole = setting.RoomShare === 'WholeRoom' && SHARED_ROOM.has(kind);
  return {
    DiscountKind: discount.kind,
    DiscountRate: (discount.percent ? discount.percent.div(100) : dec(discount.kind === 'PWD' ? setting.PwdRate : setting.SeniorRate)).toNumber(),
    RemovesVat: removesVat({ DiscountKind: discount.kind, VatRate }),
    People: discount.people, Entitled: whole ? discount.people : discount.entitled,
    DiscountIds: discount.ids.join(', '), DiscountNames: discount.names.join(', '), ApprovedBy: discount.approvedBy,
  };
}

/** A discount by law that goes from one tax setting to another takes the percent of the new one. A percent someone wrote by hand stays. */
export function lawAt(line, was, now) {
  const field = { Senior: 'SeniorRate', PWD: 'PwdRate' }[line.DiscountKind];
  if (!field) return line;
  return { ...line, RemovesVat: removesVat(line), DiscountRate: was && dec(line.DiscountRate).eq(was[field]) ? now[field] : line.DiscountRate };
}

export const discountWord = (kind) => WORDS[kind] ?? kind;
export const plainLine = (line) => Object.fromEntries(Object.entries(line).filter(([name]) => !DISCOUNT_FIELDS.includes(name)));

/**
 * Prices one line under each discount with the store's own formulas and keeps the lowest, never two together.
 * discounts are as a command takes them. Gives { line, won, amounts: [{ kind, total }] }.
 */
export async function betterDiscount(store, line, discounts, { people } = {}) {
  const tax = await taxTable(store);
  return chooseDiscount(store, line, discountsOf(discounts, { people }), tax.on(line.Night ?? line.BusinessDate));
}

export async function chooseDiscount(store, line, discounts, setting) {
  const plain = plainLine(line);
  const offers = discounts.map((d) => ({ kind: d.kind, fields: discountFields(d, line, setting) })).filter((offer) => offer.fields);
  if (offers.length === 0) return { line: { ...plain, DiscountKind: 'None' }, won: null, amounts: [] };
  return lowest(store, plain, offers);
}

/** offers: [{ kind, fields }]. On equal prices the discount by law wins, because it carries the ID record. */
export async function lowest(store, plain, offers) {
  if (offers.length === 1) return { line: { ...plain, ...offers[0].fields }, won: offers[0].kind, amounts: [] };
  const priced = await Promise.all(offers.map(async (offer) => {
    const line = { ...plain, ...offer.fields };
    return { kind: offer.kind, line, total: dec((await store.preview('folioLine', withoutNulls(line))).LineTotal) };
  }));
  const best = priced.reduce((a, b) => {
    const order = b.total.cmp(a.total);
    return order < 0 || (order === 0 && isByLaw(b.kind)) ? b : a;
  });
  return { line: best.line, won: best.kind, amounts: priced.map((p) => ({ kind: p.kind, total: stored(p.total) })) };
}

const withoutNulls = (line) => Object.fromEntries(Object.entries(line).filter(([, value]) => !isBlank(value)));

/**
 * Which discount won over all the lines that had two to choose from, and what each would have come to. The lines of one bill can have different
 * discounts to choose from. One that was never offered a kind counts there at what it costs now.
 */
export function choiceOf(chosen) {
  const both = chosen.filter((c) => c.amounts.length === 2);
  if (both.length === 0) return null;
  const kinds = [...new Set(both.flatMap((c) => c.amounts.map((a) => a.kind)))];
  const priceOf = (c, kind) => (c.amounts.find((a) => a.kind === kind) ?? c.amounts.find((a) => a.kind === c.won)).total;
  const totalFor = (kind) => stored(sumOf(both, (c) => priceOf(c, kind)));
  const winners = new Set(both.map((c) => c.won));
  return {
    won: winners.size === 1 ? both[0].won : 'Mixed',
    total: stored(sumOf(both, (c) => priceOf(c, c.won))),
    amounts: kinds.map((kind) => ({ kind, total: totalFor(kind) })),
    lines: both.map((c) => ({ description: c.line.Description, night: c.line.Night ?? null, won: c.won, amounts: c.amounts })),
  };
}
