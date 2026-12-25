// Charges on a bill: adding, voiding, correcting, discounting and moving them to another bill.
import {
  addDays, amountFrom, cmp, command, countFrom, dayFrom, dayOf, dayText, dec, fail, getBooking, getOne, groupBy, isBlank, listSome, loadFolio, mustBe, numberFrom, peso, reasonOf, stored, sumOf,
  today,
} from './common.mjs';
import { DISCOUNT_FIELDS, choiceOf, chooseDiscount, discountFields, discountsOf, discountWord, isByLaw, isUsual, lowest, noDiscountWhy, plainLine, sizeText } from './discounts.mjs';
import { isReversal, lineFacts, newLine, replacement, reversedIds, standing, undoLine, withRates } from './lines.mjs';
import { approval, billOf, changeText, lowerPrice, note } from './approvals.mjs';
import { agreedDiscount, givenDiscounts, priceAll } from './booking.mjs';
import { chargeNamed, dividedOver, isDeduction, madeFrom, vatShare } from './deductions.mjs';
import { rateOfNight, staffOf } from './rooms.mjs';
import { taxTable } from './tax.mjs';

const KINDS = ['Room', 'ExtraBed', 'ExtraBreakfast', 'LateCheckOut', 'Item', 'Function', 'Package', 'Restaurant', 'Other', 'Deduction'];
const TITLES = { ExtraBed: 'Extra bed', ExtraBreakfast: 'Extra breakfast', LateCheckOut: 'Late check-out', Function: 'Function room', Restaurant: 'Restaurant' };
const OPEN = ['Reserved', 'InHouse'];
const BY_THE_NIGHT = ['Room', 'Function', 'ExtraBed', 'ExtraBreakfast'];
const REOPEN = 'Open the booking again first.';
const TOO_MANY = 'Too many charges at once. Choose fewer.';

/** A cancelled stay can still be charged a fee, for example against its deposit. */
const mustTake = (booking, kind) => mustBe(booking, kind === 'Other' ? [...OPEN, 'Cancelled', 'NoShow'] : OPEN, booking.state === 'CheckedOut' ? REOPEN : '');

export async function addCharge(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  const kind = input.kind || (input.item ? 'Item' : input.package ? 'Package' : fail('Choose what to charge.', 'kind'));
  if (!KINDS.includes(kind)) fail('Choose what to charge.', 'kind');
  mustTake(folio.booking, kind);
  const qty = numberFrom(input.qty, 'qty', 'The quantity') ?? dec(1);
  if (qty.cmp(0) <= 0) fail('The quantity must be above zero.', 'qty');
  mustBeWhole({ Kind: kind, Qty: qty });

  const date = dateFrom(input, kind, folio, ctx);
  const tax = await taxTable(store);
  const base = withRates({ Booking: folio.booking.id, Kind: kind, BusinessDate: date, Room: input.room, Qty: qty.toNumber() }, tax);
  const priced = await PRICED[kind === 'Item' || kind === 'Package' || kind === 'LateCheckOut' ? kind : 'Typed'](store, input, folio, ctx);
  const line = { ...base, ...priced.line };
  const [first, ...rest] = isDeduction(line) ? deductionLines(folio, { ...line, ...chargeNamed(folio, input.takenFrom) }) : [line];
  if (!String(line.Description ?? '').trim()) fail('Write what the charge is for.', 'description');
  const discounts = discountsOf(input.discount ?? input.discounts);
  const chosen = await chooseDiscount(store, first, discounts, tax.on(line.BusinessDate));
  if (discounts.length > 0 && (!chosen.won || (priced.notByLaw && isByLaw(chosen.won)))) {
    fail(`The ${discountWord(discounts[0].kind)} discount does not apply to ${line.Description}.`, 'discount');
  }
  const steps = [newLine(ctx, chosen.line), ...rest.map((part) => newLine(ctx, part)), ...(priced.more ?? []).map((extra) => newLine(ctx, { ...base, ...extra }))];
  const total = await priceAll(store, steps);
  const notes = await notesFor(store, input, ctx, { line, listed: priced.listed, booking: folio.booking });
  notes.push(...await givenDiscounts(store, input, ctx, folio.booking, steps));
  return command(ctx, [...steps, ...notes], { id: steps[0].id, line: steps[0].id, booking: folio.booking.id, total, choice: choiceOf([chosen]) });
}

const FOR_LATER = ['Item', 'Package', 'Restaurant', 'Other'];

/** Something ordered for a later day of the stay counts as a sale of that day. */
function dateFrom({ date }, kind, folio, ctx) {
  if (isBlank(date)) return today(ctx);
  const day = dayFrom(date, 'date', 'charge');
  if (day < today(ctx)) fail(`${dayText(day)} is already over. Choose today or a later day.`, 'date');
  if (day > today(ctx) && !FOR_LATER.includes(kind)) fail('Only an item, a package, a restaurant bill or another charge can be for a later day.', 'date');
  if (day > today(ctx) && !folio.nights.some((night) => night.Night === day)) fail(`The guests have no room on ${dayText(day)}. Choose a night of their stay.`, 'date');
  return day;
}

/** One line, or one for each setting of rates on the bill when the deduction is from all of it. */
const deductionLines = (folio, line) => (isBlank(line.TakenFrom) ? dividedOver(folio, line) : [line]).map((part) => ({ ...part, ...vatShare(folio, part) }));

/** The store refuses anything else. A free night is a charge of 0, and not a part of a night. */
function mustBeWhole({ Kind, Qty, RoomNight }) {
  if (RoomNight && ['Room', 'Function'].includes(Kind) && !dec(Qty).eq(1)) fail('The charge for a room and a night is for one whole night. Change its price instead.', 'qty');
  if ([...BY_THE_NIGHT, 'Package'].includes(Kind) && !dec(Qty).eq(dec(Qty).round(0))) fail('Nights, beds, breakfasts and packages are charged in whole numbers.', 'qty');
}

async function notesFor(store, input, ctx, { line, listed, booking }) {
  const agreed = await agreedDiscount(store, input, ctx, booking);
  if (['Room', 'Function'].includes(line.Kind)) {
    const who = await approval(store, input, ctx, 'A room charge written by hand');
    return [...agreed, note(ctx, { action: 'Room charge by hand', ...billOf(booking), detail: `${line.Description}: ${peso(dec(line.UnitPrice).mul(line.Qty))}`, reason: input.reason }, who)];
  }
  if (!isDeduction(line)) return [...agreed, ...await lowerPrice(store, input, ctx, { typed: priceTyped(input), listed, what: line.Description, booking, reason: input.reason })];
  const who = await approval(store, input, ctx, 'A deduction');
  return [...agreed, note(ctx, { action: 'Deduction', ...billOf(booking), detail: `${line.Description}: ${peso(dec(line.UnitPrice).mul(line.Qty))}`, reason: input.reason }, who)];
}

const PRICED = {
  async Typed(store, input, folio, ctx) {
    const price = priceTyped(input) ?? fail('Write the price.', 'unitPrice');
    const off = input.kind === 'Deduction';
    if (!off && price.cmp(0) < 0) fail('Use a deduction for an amount below zero.', 'unitPrice');
    return { line: { Description: input.description || TITLES[input.kind], UnitPrice: (off ? price.abs().neg() : price).toNumber() }, listed: await extraPrice(store, input, folio, ctx) };
  },
  async Item(store, input) {
    const item = await getOne(store, 'item', input.item, 'Choose the item.', 'item');
    if (item.Inactive) fail(`${item.Name} is not sold any more.`, 'item');
    const price = priceTyped(input) ?? (isBlank(item.Price) ? fail(`${item.Name} has no price. Write one.`, 'unitPrice') : dec(item.Price));
    return { line: { Item: item.id, Description: input.description || item.Name, UnitPrice: notBelowZero(price) }, listed: isBlank(item.Price) ? null : dec(item.Price), notByLaw: item.DiscountEligible === false };
  },
  async Package(store, input) {
    const pack = await getOne(store, 'hotelPackage', input.package, 'Choose the package.', 'package');
    if (pack.Inactive) fail(`${pack.Name} is not sold any more.`, 'package');
    const line = { Package: pack.id, Description: input.description || pack.Name, UnitPrice: notBelowZero(priceTyped(input) ?? dec(pack.Price)) };
    const extra = Math.max(0, (countFrom(input.guests, 'guests', 'The number of guests') ?? 0) - included(pack, input.qty || 1));
    const listed = dec(pack.Price);
    if (extra === 0) return { line, listed };
    return { line, listed, more: [extraGuests(pack, extra)] };
  },
  async LateCheckOut(store, input, folio, ctx) {
    const typedPrice = priceTyped(input);
    const listed = typedPrice ? null : await latePrice(store, input, folio, ctx);
    return { line: { Description: input.description || TITLES.LateCheckOut, UnitPrice: notBelowZero(typedPrice ?? listed) } };
  },
};

/** What the guest's own price list says for one more bed or breakfast, or null when it says nothing. */
async function extraPrice(store, input, folio, ctx) {
  if (!['ExtraBed', 'ExtraBreakfast'].includes(input.kind)) return null;
  const nights = folio.nights.filter((n) => n.Rate && (isBlank(input.room) || n.Room === input.room));
  const night = nights.findLast((n) => n.Night <= today(ctx)) ?? nights[0];
  const price = night && (await rateOfNight(store, night))[input.kind];
  return isBlank(price) ? null : dec(price);
}

const EXTRA_GUESTS = ', extra guests';
const included = (pack, packages) => Number(pack.GuestsIncluded ?? 0) * Number(packages);
export const isExtraGuests = (line) => line.Kind === 'Package' && line.Description.endsWith(EXTRA_GUESTS);

function extraGuests(pack, count) {
  if (isBlank(pack.ExtraGuestPrice)) fail(`${pack.Name} has no price for more guests.`, 'guests');
  return { Package: pack.id, Description: pack.Name + EXTRA_GUESTS, Qty: count, UnitPrice: pack.ExtraGuestPrice };
}

/** The line for guests above the number a package includes, when this line is that package. */
function extraGuestsOf(folio, line) {
  if (line.Kind !== 'Package' || isExtraGuests(line)) return null;
  const found = standing(folio.lines).filter((l) => l.Package === line.Package && isExtraGuests(l));
  if (found.length > 1) fail('This package is on the bill more than once. Change the line for the extra guests by itself.', 'line');
  return found[0] ?? null;
}

const priceTyped = (input) => amountFrom(input.unitPrice, 'unitPrice', 'The price');
const notBelowZero = (price) => (price.cmp(0) < 0 ? fail('A price cannot be below zero.', 'unitPrice') : price.toNumber());

const manilaTime = (instant) => new Date(new Date(instant).getTime() + 8 * 3600000).toISOString().slice(11, 16);

/** The nights a guest leaves late after: those the booking holds, or on the bill of somebody who pays for another guest, those that were charged. */
function lastNights(folio, charged, room) {
  const wanted = (rows) => rows.filter((row) => isBlank(room) || row.Room === room);
  const held = wanted(folio.nights.filter((night) => !night.isDay));
  const nights = held.length > 0 ? held : wanted(charged);
  const last = nights.map((night) => night.Night).sort().at(-1);
  return { last, rooms: [...new Set(nights.filter((night) => night.Night === last).map((night) => night.Room))] };
}

/** The last night of a room that had a price. A night given for nothing is a present of that night, not of the hours after it. */
function lastPrice(charged, room) {
  const own = charged.filter((line) => line.Room === room).sort((a, b) => cmp(a.Night, b.Night));
  return own.findLast((line) => line.UnitPrice > 0) ?? own.at(-1);
}

/** The share of a night's price the house rules ask for, and the whole price once the late hours are over. Without a room named, it is for all of them. */
async function latePrice(store, input, folio, ctx) {
  const [business] = await listSome(store, 'business', { limit: 1 });
  const charged = standing(folio.lines).filter((l) => l.Kind === 'Room' && l.Night);
  const { last, rooms } = lastNights(folio, charged, input.room);
  const late = rooms.map((room) => lastPrice(charged, room));
  if (!business?.LateRate || late.length === 0) fail('Write the price for the late check-out.', 'unitPrice');
  const unknown = rooms.find((_, i) => !late[i]);
  if (unknown) fail(`Room ${(await store.get(unknown))?.data.Code ?? ''} has no price on this bill. Write the price for the late check-out.`, 'unitPrice');
  const [now, until] = [`${dayOf(ctx.now)} ${manilaTime(ctx.now)}`, `${addDays(last, 1)} ${business.LateUntil}`];
  return sumOf(late, 'UnitPrice').mul(business.LateUntil && now > until ? 1 : business.LateRate).round(2);
}

async function lineAndFolio(store, input) {
  const line = await getOne(store, 'folioLine', input.line, 'Choose the charge.', 'line');
  const folio = await loadFolio(store, line.Booking);
  mustStand(folio, line);
  return { line, folio };
}

function mustStand(folio, line) {
  if (line.state !== 'Posted') fail('This charge was already voided.', 'line');
  if (line.Sale) fail('This charge came from the till. Void the sale there, or take the goods back there.', 'line');
  if (isReversal(line)) fail('This line already takes another one back. Post a new charge instead.', 'line');
  if (reversedIds(folio.lines).has(line.id)) fail('This charge was already taken back.', 'line');
  mustTake(folio.booking, line.Kind);
}

export async function voidCharge(store, input, ctx) {
  const { line, folio } = await lineAndFolio(store, input);
  const reason = reasonOf(input, 'voiding this charge');
  const who = await approval(store, input, ctx, 'Voiding a charge');
  const charged = [line, extraGuestsOf(folio, line)].filter(Boolean);
  const off = madeFrom(folio.lines, charged);
  const gone = [...charged, ...off];
  const steps = [
    ...gone.flatMap((l) => undoLine(l, ctx, reason)),
    note(ctx, { action: 'Charge voided', ...billOf(folio.booking), detail: `${line.Description}: ${peso(sumOf(gone, 'LineTotal'))}`, reason }, who),
  ];
  const warnings = [...off.map((l) => `The deduction ${l.Description} of ${amountOff(l)} was made from this charge, so it was taken off too.`), ...leftBehind(folio, gone)];
  return command(ctx, steps, { id: line.id, line: line.id, booking: line.Booking, reversed: steps[0].op === 'create', warnings });
}

const amountOff = (line) => peso(dec(line.LineTotal).abs());

/** A deduction of the whole bill does not say which charge it was for, so the clerk has to. */
function leftBehind(folio, gone) {
  if (gone.every(isDeduction)) return otherParts(folio, gone);
  const whole = standing(folio.lines).filter((l) => isDeduction(l) && !l.Sale && isBlank(l.TakenFrom) && !gone.includes(l));
  return whole.map((l) => `The deduction ${l.Description} of ${amountOff(l)} stays on this bill. If it was for this charge, void it too.`);
}

/** A deduction from the whole bill is one line for each setting of rates, and each of them can be voided alone. */
function otherParts(folio, gone) {
  const isPart = (l) => gone.some((one) => isBlank(one.TakenFrom) && isBlank(l.TakenFrom) && l.Description === one.Description && l.MadeOn === one.MadeOn && l.TaxSetting !== one.TaxSetting);
  const parts = standing(folio.lines).filter((l) => isDeduction(l) && !gone.includes(l) && isPart(l));
  return parts.map((l) => `Another ${amountOff(l)} of the deduction ${l.Description} stays on this bill, from charges with other rates. If all of it has to go, void it too.`);
}

export async function correctCharge(store, input, ctx) {
  const { line, folio } = await lineAndFolio(store, input);
  const reason = reasonOf(input, 'correcting this charge');
  const change = input.change ?? {};
  const facts = {};
  if (!isBlank(change.qty)) facts.Qty = numberFrom(change.qty, 'qty', 'The quantity').toNumber();
  if (facts.Qty !== undefined && facts.Qty <= 0) fail('The quantity must be above zero. To remove the charge, void it.', 'qty');
  if (!isBlank(change.unitPrice)) facts.UnitPrice = changedPrice(change, line);
  if (!isBlank(change.description)) facts.Description = change.description;
  if (!isBlank(change.kind)) facts.Kind = change.kind;
  let next = { ...lineFacts(line), ...facts };
  if (next.Kind !== line.Kind && line.RoomNight) fail('This charge belongs to a night and stays what it is. Void it and write another one.', 'kind');
  if (next.Kind !== line.Kind) Object.assign(next, { Item: null, Package: null });
  mustBeWhole(next);
  if (change.discount !== undefined) mustTakeDiscount(change.discount, line, next.Item ? (await store.get(next.Item))?.data : null);
  if (change.discount !== undefined) next = (await rediscounted(store, next, change.discount, headsOf(folio), line.Night ?? line.BusinessDate)).line;
  const share = isDeduction(next) ? vatShare(folio, next, isDeduction(line) ? line : null) : { ExemptBack: null, TakenFrom: null };
  const step = replacement(line, ctx, { ...withoutOldDiscount(next), Description: next.Description, ...share });
  const steps = [...undoLine(line, ctx, reason), step, ...await guestsChanged(store, folio, line, change, ctx, reason)];
  const total = await priceAll(store, steps.filter((s) => s.data.Qty > 0));
  steps.push(...await agreedDiscount(store, { ...input, discount: change.discount, reason }, ctx, folio.booking), ...await loweredNote(store, input, ctx, { line, next, folio, reason }));
  return command(ctx, steps, { id: step.id, line: step.id, booking: line.Booking, total });
}

function mustTakeDiscount(given, line, item) {
  const why = [given].flat().filter((d) => d?.kind && d.kind !== 'None').map((d) => noDiscountWhy(d.kind, line, item));
  if (why.length > 0 && why.every(Boolean)) fail(`${line.Description}: ${why[0]}.`, 'discount');
}

/** Fewer of something, or a lower price, takes money off a bill just as a void does, so it asks for the same approval. */
async function loweredNote(store, input, ctx, { line, next, folio, reason }) {
  const [before, after] = [dec(line.Qty).mul(line.UnitPrice), dec(next.Qty).mul(next.UnitPrice)];
  if (after.cmp(before) >= 0) return [];
  const who = await approval(store, input, ctx, 'Lowering a charge');
  return [note(ctx, { action: 'Charge lowered', ...billOf(folio.booking), detail: `${line.Description}: from ${peso(before)} to ${peso(after)}`, reason }, who)];
}

/** A new number of guests for a package changes only the line for the guests above the included number. */
async function guestsChanged(store, folio, line, change, ctx, reason) {
  if (isBlank(change.guests)) return [];
  if (line.Kind !== 'Package') fail('Only a package has a number of guests.', 'guests');
  const pack = await getOne(store, 'hotelPackage', line.Package, 'Choose the package.', 'package');
  const had = extraGuestsOf(folio, line);
  const extra = Math.max(0, countFrom(change.guests, 'guests', 'The number of guests') - included(pack, isBlank(change.qty) ? line.Qty : change.qty));
  const next = extra === 0 ? [] : [had ? replacement(had, ctx, { Qty: extra }) : replacement(line, ctx, extraGuests(pack, extra))];
  return [...(had ? undoLine(had, ctx, reason) : []), ...next];
}

function changedPrice(change, line) {
  const price = priceTyped(change);
  return isDeduction({ Kind: change.kind ?? line.Kind }) ? price.abs().neg().toNumber() : notBelowZero(price);
}

/** Every discount field is named, so that one the new line does not have is cleared and not kept from the old line. */
const withoutOldDiscount = (line) => ({ ...Object.fromEntries(DISCOUNT_FIELDS.map((name) => [name, null])), DiscountKind: 'None', ...line });

const headsOf = ({ booking }) => Number(booking.Adults ?? 1) + Number(booking.Children ?? 0);

async function rediscounted(store, line, input, people, day) {
  const tax = await taxTable(store);
  return chooseDiscount(store, line, discountsOf(input, { people }), tax.on(day));
}

/** The charges this discount is for: { lines, none }. `none` are chosen ones that get nothing, each with why. */
async function linesFor(store, folio, input, discounts) {
  const current = standing(folio.lines).filter((line) => !isDeduction(line) && !line.Sale);
  const items = new Map(await Promise.all(current.map(async (line) => [line.id, line.Item ? (await store.get(line.Item))?.data : null])));
  if (!Array.isArray(input.lines)) {
    if (discounts.length === 0) return { lines: current.filter((line) => (line.DiscountKind ?? 'None') !== 'None'), none: [] };
    const { kind } = discounts.find((d) => isByLaw(d.kind)) ?? discounts[0];
    return { lines: current.filter((line) => isUsual(kind, line, items.get(line.id))), none: [] };
  }
  if (input.lines.length === 0) fail('Choose at least one charge.', 'lines');
  const chosen = input.lines.map((id) => current.find((line) => line.id === id) ?? fail('One of these charges cannot take a discount. Choose again.', 'lines'));
  const why = (line) => discounts.map((d) => noDiscountWhy(d.kind, line, items.get(line.id)));
  const isOut = (line) => discounts.length > 0 && why(line).every(Boolean);
  return { lines: chosen.filter((line) => !isOut(line)), none: chosen.filter(isOut).map((line) => ({ line: line.id, description: line.Description, why: why(line)[0] })), items };
}

/** Replaces the discount of the chosen charges. A charge that already has a promo keeps whichever costs the guest less, never both. */
export async function applyDiscount(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, OPEN, folio.booking.state === 'CheckedOut' ? REOPEN : '');
  const discounts = discountsOf(input.discount ?? input.discounts, { people: headsOf(folio) });
  const said = String(input.reason ?? '').trim() || (discounts.length > 0 ? `${discounts.map((d) => discountWord(d.kind)).join(' or ')} discount` : 'discount removed');
  const both = discounts.find((d) => d.percent && d.amount && !isByLaw(d.kind));
  const reason = both ? `${sizeText(both)}: ${said}` : said;
  const { lines, none, items } = await linesFor(store, folio, input, discounts);
  const tax = await taxTable(store);
  const chosen = [];
  const steps = [];
  for (const line of lines) {
    const open = discounts.filter((d) => !items || !noDiscountWhy(d.kind, line, items.get(line.id)));
    const pick = await offerTo(store, line, open, tax.on(line.Night ?? line.BusinessDate));
    if (pick.won) chosen.push(pick);
    if (sameDiscount(line, pick.line)) continue;
    steps.push(...undoLine(line, ctx, reason), replacement(line, ctx, withoutOldDiscount(pick.line)));
  }
  if (steps.length === 0) fail(none.length > 0 ? `${none.map((one) => `${one.description}: ${one.why}`).join('. ')}.` : chosen.length > 0 ? 'These charges already have the better discount.' : 'There is no charge here that this discount applies to.', 'lines');
  const added = steps.filter((s) => s.op === 'create');
  const change = dec(await priceAll(store, added)).sub(sumOf(lines.filter((l) => steps.some((s) => s.op === 'transition' && s.id === l.id)), 'LineTotal'));
  steps.push(...await agreedDiscount(store, { ...input, reason }, ctx, folio.booking), ...await givenDiscounts(store, { ...input, reason: both ? reason : input.reason }, ctx, folio.booking, added));
  if (discounts.length === 0) steps.push(note(ctx, { action: 'Discount taken off', ...billOf(folio.booking), detail: `${added.length} ${added.length === 1 ? 'charge' : 'charges'}${changeText(change)}`, reason: input.reason }, { staff: await staffOf(store, ctx) }));
  return command(ctx, steps, {
    id: folio.booking.id, booking: folio.booking.id, lines: lines.length, change: stored(change), choice: choiceOf(chosen), replaced: replacedDiscounts(lines, steps), none,
  }, TOO_MANY);
}

/** The discounts these charges had until now and lose: [{ kind, percentOff, amountOff, charges, off }], so that a new one is never put in their place unseen. */
function replacedDiscounts(lines, steps) {
  const next = new Map(steps.filter((s) => s.op === 'create').map((s) => [s.data.Replaces, s.data]));
  const lost = lines.filter((line) => next.has(line.id) && (line.DiscountKind ?? 'None') !== 'None');
  const groups = groupBy(lost, (line) => [line.DiscountKind, line.PercentOff ?? '', line.AmountOff ?? ''].join('|'));
  return [...groups.values()].map((same) => ({
    kind: same[0].DiscountKind, percentOff: same[0].PercentOff ?? null, amountOff: same[0].AmountOff ?? null, charges: same.length,
    off: stored(sumOf(same, 'LessVat').add(sumOf(same, 'StatutoryDiscount')).add(sumOf(same, 'OtherDiscount'))),
  }));
}

/** The new discounts, plus the one of the other family the line already has: a senior who shows a card late may have a promo. */
async function offerTo(store, line, discounts, setting) {
  const plain = plainLine(lineFacts(line));
  if (discounts.length === 0) return { line: { ...plain, DiscountKind: 'None' }, won: null, amounts: [] };
  const offers = discounts.map((d) => ({ kind: d.kind, fields: discountFields(d, line, setting) })).filter((offer) => offer.fields);
  if (offers.length === 0) return { line: lineFacts(line), won: null, amounts: [] };
  const had = line.DiscountKind ?? 'None';
  if (had !== 'None' && discounts.every((d) => isByLaw(d.kind) !== isByLaw(had))) {
    offers.push({ kind: had, fields: Object.fromEntries(DISCOUNT_FIELDS.map((name) => [name, line[name]])) });
  }
  return lowest(store, plain, offers);
}

const sameDiscount = (line, next) => DISCOUNT_FIELDS.filter((name) => name !== 'ApprovedBy').every((name) => String(line[name] ?? blankOf(name)) === String(next[name] ?? blankOf(name)));
const blankOf = (name) => (name === 'DiscountKind' ? 'None' : '');

/** Moves charges to another bill: taken back here, posted there, with the same price and discount. The deductions made from them go along. */
export async function transferCharge(store, input, ctx) {
  const reason = reasonOf(input, 'moving this charge');
  const ids = Array.isArray(input.lines) ? input.lines : [input.line];
  if (ids.length === 0) fail('Choose at least one charge.', 'line');
  const lines = await Promise.all(ids.map((id) => getOne(store, 'folioLine', id, 'Choose the charge.', 'line')));
  if (new Set(lines.map((l) => l.Booking)).size > 1) fail('Move charges of one bill at a time.', 'line');
  const [folio, target] = await Promise.all([loadFolio(store, lines[0].Booking), getBooking(store, input.toBooking)]);
  if (target.id === folio.booking.id) fail('Choose another bill than this one.', 'toBooking');
  mustBe(target, OPEN, target.state === 'CheckedOut' ? REOPEN : '');
  for (const line of lines) {
    mustStand(folio, line);
    // Giving up a night takes its charge off its own bill only, so a night to come has to stay there.
    if (line.RoomNight && line.Night >= today(ctx) && dayOf(ctx.now) <= line.Night) fail('A night that is still to come stays on its own bill. Move it once it is over.', 'line');
  }
  const chosen = folio.lines.filter((line) => ids.includes(line.id));
  const gone = [...chosen, ...madeFrom(folio.lines, chosen)];
  const moved = new Map();
  for (const line of [...gone.filter((l) => !isDeduction(l)), ...gone.filter(isDeduction)]) moved.set(line.id, replacement(line, ctx, { Booking: target.id, TakenFrom: moved.get(line.TakenFrom)?.id ?? null }));
  const steps = [...gone.flatMap((line) => undoLine(line, ctx, reason)), ...moved.values(), ...await movedNotes(store, input, ctx, { folio, target, gone, reason })];
  return command(ctx, steps, { id: target.id, booking: folio.booking.id, toBooking: target.id, lines: gone.length, warnings: leftBehind(folio, gone) }, TOO_MANY);
}

/** One note for each of the two bills, because either of them can be the one that somebody asks about. */
async function movedNotes(store, input, ctx, { folio, target, gone, reason }) {
  const who = gone.some(isDeduction) ? await approval(store, input, ctx, 'Moving a deduction to another bill') : { staff: await staffOf(store, ctx) };
  const what = `${gone.map((line) => line.Description).join(', ')}: ${peso(sumOf(gone, 'LineTotal'))}`;
  const [from, to] = [billOf(folio.booking), billOf(target)];
  const one = (bill, detail) => note(ctx, { action: 'Charge moved', ...bill, detail, reason }, who);
  return [one(from, `${what}, to ${to.subject}`), one(to, `${what}, from ${from.subject}`)];
}
