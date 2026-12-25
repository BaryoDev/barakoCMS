// Changes to a booking that is already made: another room, a room less, and the price, breakfast and extras of the nights to come.
import {
  amountFrom, clockDay, command, countFrom, datedText, dayFrom, dayText, dec, fail, isBlank, later, loadFolio, mustBe, peso, reasonOf, stayOf, stored, sumOf, today,
} from './common.mjs';
import { agreedDiscount, extrasOf, givenDiscounts, mustHaveExtras, nightSteps, priceAll, roomLineText, roomsFor, typedPrice } from './booking.mjs';
import { billOf, changeText, lowerPrice, note } from './approvals.mjs';
import { choiceOf, discountsOf, isByLaw, plainLine } from './discounts.mjs';
import { holdNight, releaseNight } from './history.mjs';
import { enterRooms, leaveRooms } from './keys.mjs';
import { lineFacts, newLine, replacement, standing, undoLine, withRates } from './lines.mjs';
import { owedOn } from './money.mjs';
import { MOST_NIGHTS, getRoom, markRoom, mustBeFree, mustBeReady, nightsOf, priceOn, rateFor, rateOfNight, staffOf } from './rooms.mjs';
import { dropNights, owedWithout } from './stay.mjs';
import { taxTable } from './tax.mjs';

const OPEN = ['Reserved', 'InHouse'];
const TOO_MANY = 'This changes too many nights at once. Choose fewer nights at a time.';

async function openFolio(store, input) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, OPEN, folio.booking.state === 'CheckedOut' ? 'Open the booking again first.' : '');
  return folio;
}

/** Adds a room or a function room to a booking, for its own dates. Without dates it is for the rest of the stay. */
export async function addRoom(store, input, ctx) {
  const folio = await openFolio(store, input);
  const { booking } = folio;
  const stay = stayOf(folio);
  const from = dayFrom(isBlank(input.from) ? later(stay.arrival, today(ctx)) : input.from, 'from', 'first');
  const to = dayFrom(isBlank(input.to) ? stay.departure : input.to, 'to', 'last');
  if (from < today(ctx)) fail(`${dayText(from)} is already over. Choose today or a later day.`, 'from');
  if (from < stay.arrival) fail(`The booking starts on ${dayText(stay.arrival)}. A room before that needs its own booking.`, 'from');
  if (to <= from) fail('The last day must be after the first.', 'to');
  const days = nightsOf(from, to);
  if (days.length > MOST_NIGHTS) fail(`Add at most ${MOST_NIGHTS} nights at a time.`, 'to');
  const rooms = await roomsFor(store, [input]);
  await mustBeFree(store, [rooms[0].room], days, 'room');
  if (booking.state === 'InHouse' && from <= clockDay(ctx)) await mustBeReady(store, [rooms[0].room]);

  const people = Number(booking.Adults ?? 1) + Number(booking.Children ?? 0);
  const { steps, chosen } = await nightSteps(store, { rooms, days, booking: booking.id, discounts: discountsOf(input.discount ?? input.discounts, { people }), eventName: String(input.eventName ?? '').trim() }, ctx);
  const total = await priceAll(store, steps);
  if (booking.state === 'InHouse' && from <= clockDay(ctx)) {
    const { id, data } = steps.find((s) => s.contentType === 'roomNight');
    steps.push(...(await enterRooms(store, ctx, { booking: booking.id, nights: [{ ...data, id }] })).steps);
  }
  steps.push(...await typedPrice(store, input, ctx, rooms[0], booking), ...await agreedDiscount(store, input, ctx, booking), ...await givenDiscounts(store, input, ctx, booking, steps));
  const hasDiscount = standing(folio.lines).some((line) => line.RoomNight && (line.DiscountKind ?? 'None') !== 'None');
  const warnings = hasDiscount && !input.discount ? ['The discount on this bill is not given on the new room. Add it if it applies.'] : [];
  return command(ctx, steps, { id: booking.id, booking: booking.id, room: rooms[0].room.id, nights: days.length, total, choice: choiceOf(chosen), warnings }, TOO_MANY);
}

/** The nights of one room that a change is about: the dates given, or every night from the first day on. */
function nightsToChange(folio, room, input, first) {
  const own = folio.nights.filter((n) => n.Room === room.id);
  if (own.length === 0) fail(`Room ${room.Code} is not on this booking.`, 'room');
  const wanted = isBlank(input.nights) ? null : [input.nights].flat();
  const over = wanted?.find((day) => day < first);
  if (over) fail(`${dayText(over)} is over. Correct its charge on the bill instead.`, 'nights');
  const missing = wanted?.find((day) => !own.some((n) => n.Night === day));
  if (missing) fail(`Room ${room.Code} is not booked on ${dayText(missing)}.`, 'nights');
  const chosen = own.filter((n) => (wanted ? wanted.includes(n.Night) : n.Night >= first));
  return chosen.length > 0 ? chosen : fail(`Room ${room.Code} has no nights to come on this booking.`, 'nights');
}

/** The key of a room whose nights are over comes back while the guests in the other rooms of the bill stay. */
async function giveBack(store, ctx, { booking, lines, payments }, room) {
  const [back, all] = await Promise.all([leaveRooms(store, ctx, booking.id, room.id), leaveRooms(store, ctx, booking.id)]);
  if (back.length === 0) fail(`Room ${room.Code} was already given back.`, 'room');
  if (all.length === back.length) fail('This is the last room of the stay. Check the guest out instead.', 'room');
  const { balance } = owedOn(lines, payments);
  return command(ctx, [...back, markRoom(ctx, room.id, 'Dirty', { Note: 'Guest gave up this room' })], { id: booking.id, booking: booking.id, room: room.id, nightsReleased: 0, balance: stored(balance), warnings: [] });
}

/** Takes a room, or some of its days, off a booking while the rest stays. */
export async function removeRoom(store, input, ctx) {
  const [folio, room] = await Promise.all([openFolio(store, input), getRoom(store, input.room, 'room')]);
  const reason = reasonOf(input, 'taking this room off');
  const { booking } = folio;
  const first = booking.state === 'InHouse' ? clockDay(ctx) : today(ctx);
  const isOver = isBlank(input.nights) && !folio.nights.some((n) => n.Room === room.id && n.Night >= first);
  if (booking.state === 'InHouse' && isOver && folio.nights.some((n) => n.Room === room.id)) return giveBack(store, ctx, folio, room);
  const chosen = nightsToChange(folio, room, input, first);
  const rest = folio.nights.filter((n) => !chosen.includes(n));
  if (!rest.some((n) => n.Night >= first)) {
    fail(booking.state === 'InHouse' ? 'Nothing would be left of the stay. Check the guest out instead.' : 'Nothing would be left of the booking. Cancel it instead.', 'room');
  }
  const dropped = dropNights(folio, chosen, ctx, reason);
  const { balance } = owedWithout(folio, dropped.lines);
  const wasUsed = booking.state === 'InHouse' && !rest.some((n) => n.Room === room.id && n.Night >= today(ctx)) && folio.nights.some((n) => n.Room === room.id && n.Night <= today(ctx));
  const from = chosen.map((n) => n.Night).sort();
  const detail = `Room ${room.Code}, ${from.length === 1 ? datedText(from[0]) : `${from.length} nights from ${datedText(from[0])}`}${changeText(sumOf(dropped.lines, 'LineTotal').neg())}`;
  const kept = note(ctx, { action: 'Room taken off', ...billOf(booking), detail, reason }, { staff: await staffOf(store, ctx) });
  const steps = wasUsed ? [...dropped.steps, ...await leaveRooms(store, ctx, booking.id, room.id), markRoom(ctx, room.id, 'Dirty', { Note: 'Guest gave up this room' })] : dropped.steps;
  const warnings = balance.cmp(0) < 0 ? [`${peso(balance.neg())} was paid too much. Give it back.`] : [];
  return command(ctx, [...steps, kept], { id: booking.id, booking: booking.id, room: room.id, nightsReleased: chosen.length, balance: stored(balance), warnings }, TOO_MANY);
}

/** Each night to change with its standing charges. A night whose room charge was taken off has no price to change. */
async function chargedNights(store, input, ctx) {
  const [folio, room] = await Promise.all([openFolio(store, input), getRoom(store, input.room, 'room')]);
  const lines = standing(folio.lines);
  const nights = nightsToChange(folio, room, input, today(ctx)).map((night) => {
    const own = lines.filter((line) => line.RoomNight === night.id);
    return { night, own, main: own.find((line) => ['Room', 'Function'].includes(line.Kind)) };
  });
  const free = nights.find(({ main }) => !main);
  if (free && !isBlank(input.nights)) fail(`${dayText(free.night.Night)} has no room charge to change.`, 'nights');
  const charged = nights.filter(({ main }) => main);
  return charged.length > 0 ? { folio, room, nights: charged } : fail('These nights have no room charge to change.', 'nights');
}

/** A night is never edited: it is given up and held again, and all its charges are written again for the new one. */
function holdAgain({ night, own }, facts, changeOf, ctx, reason) {
  const held = ctx.id();
  return [
    releaseNight(ctx, night),
    holdNight(ctx, held, { Room: night.Room, Night: night.Night, Booking: night.Booking, Hold: 'Guest', Rate: night.Rate, RateName: night.RateName, RateFrom: facts.Rate ? null : night.id, Breakfast: Boolean(night.Breakfast), Note: night.Note, ...facts }),
    ...own.flatMap((line) => [...undoLine(line, ctx, reason), replacement(line, ctx, { RoomNight: held, ...changeOf(line) })]),
  ];
}

async function changed(store, folio, steps, ctx, more) {
  const undone = new Set(steps.filter((s) => s.op === 'transition').map((s) => s.id));
  const added = dec(await priceAll(store, steps));
  const change = folio.lines.filter((line) => undone.has(line.id)).reduce((left, line) => left.sub(line.LineTotal), added);
  const balance = owedOn(folio.lines, folio.payments).balance.add(change);
  const warnings = balance.cmp(0) < 0 ? [`${peso(balance.neg())} was paid too much. Give it back.`] : [];
  return command(ctx, steps, { id: folio.booking.id, booking: folio.booking.id, change: stored(change), balance: stored(balance), warnings, ...more }, TOO_MANY);
}

/** Breakfast in the room price, on or off. The guest pays or saves the difference of the price list, also on an agreed price. */
export async function setBreakfast(store, input, ctx) {
  const { folio, room, nights } = await chargedNights(store, input, ctx);
  const on = Boolean(input.on);
  const wanted = nights.filter(({ night }) => Boolean(night.Breakfast) !== on);
  if (wanted.length === 0) fail(`Breakfast is already ${on ? 'on' : 'off'} for these nights.`, 'nights');
  const reason = String(input.reason ?? '').trim() || (on ? 'With breakfast' : 'Without breakfast');
  const steps = [];
  for (const one of wanted) {
    const rate = await rateOfNight(store, one.night);
    const difference = priceOn(rate, true).sub(priceOn(rate, false));
    const price = dec(one.main.UnitPrice).add(on ? difference : difference.neg());
    if (price.cmp(0) < 0) fail('The price of this night is lower than its breakfast. Change the price instead.', 'nights');
    const main = { UnitPrice: price.toNumber(), Description: roomLineText(room, one.night.RateName, on) };
    steps.push(...holdAgain(one, { Breakfast: on }, (line) => (line === one.main ? main : {}), ctx, reason));
  }
  return changed(store, folio, steps, ctx, { nights: wanted.length });
}

/** Another price from the list, or one typed by hand, for the nights to come. Breakfast, extras and discount stay as they are. */
export async function changeRate(store, input, ctx) {
  const { folio, room, nights } = await chargedNights(store, input, ctx);
  const reason = reasonOf(input, 'changing the price');
  const typed = amountFrom(input.price, 'price', 'The price');
  if (!typed && isBlank(input.rate)) fail('Choose a price from the list, or write one.', 'rate');
  if (typed && typed.cmp(0) < 0) fail('A price cannot be below zero.', 'price');
  const steps = [];
  const notes = [];
  let count = 0;
  for (const one of nights) {
    const { night, main } = one;
    const rate = isBlank(input.rate) ? await rateOfNight(store, night) : await rateFor(store, room, input.rate);
    const listed = priceOn(rate, night.Breakfast);
    const price = typed ?? listed;
    if (rate.id === night.Rate && price.eq(main.UnitPrice)) continue;
    count += 1;
    if (notes.length === 0) notes.push(...await lowerPrice(store, input, ctx, { typed, listed, what: `Room ${room.Code}, ${nights.length} night(s)`, booking: folio.booking, reason }));
    if (rate.id === night.Rate) {
      steps.push(...undoLine(main, ctx, reason), replacement(main, ctx, { UnitPrice: price.toNumber() }));
      continue;
    }
    const changeOf = (line) => {
      if (line === main) return { UnitPrice: price.toNumber(), Description: roomLineText(room, rate.Name, night.Breakfast) };
      return isBlank(rate[line.Kind]) ? {} : { UnitPrice: rate[line.Kind] };
    };
    steps.push(...holdAgain(one, { Rate: rate.id, RateName: rate.Name }, changeOf, ctx, reason));
  }
  if (count === 0) fail('These nights already have this price.', 'rate');
  const made = await changed(store, folio, steps, ctx, { nights: count });
  if (notes.length === 0) {
    const what = typed ? peso(typed) : `price ${(await rateFor(store, room, input.rate)).Name}`;
    notes.push(note(ctx, { action: 'Price changed', ...billOf(folio.booking), detail: `Room ${room.Code}, ${count} ${count === 1 ? 'night' : 'nights'}: ${what}${changeText(made.result.change)}`, reason }, { staff: await staffOf(store, ctx) }));
  }
  return command(ctx, [...steps, ...notes], made.result, TOO_MANY);
}

/** Extra beds and extra breakfasts for the nights to come. A number that is left out stays as it is. */
export async function setExtras(store, input, ctx) {
  const [{ folio, room, nights }, tax] = await Promise.all([chargedNights(store, input, ctx), taxTable(store)]);
  const beds = countFrom(input.extraBeds, 'extraBeds', 'The number of extra beds');
  const breakfasts = countFrom(input.extraBreakfasts, 'extraBreakfasts', 'The number of extra breakfasts');
  if (beds !== null && beds < 0) fail('The number of extra beds cannot be below zero.', 'extraBeds');
  const reason = String(input.reason ?? '').trim() || 'Extra beds or breakfasts changed';
  const steps = [];
  for (const { night, own, main } of nights) {
    const rate = await rateOfNight(store, night);
    const now = Object.fromEntries(['ExtraBed', 'ExtraBreakfast'].map((kind) => [kind, own.find((line) => line.Kind === kind)]));
    const next = { ExtraBed: beds ?? now.ExtraBed?.Qty ?? 0, ExtraBreakfast: breakfasts ?? now.ExtraBreakfast?.Qty ?? 0 };
    mustHaveExtras(rate, next.ExtraBed, next.ExtraBreakfast, 'extraBreakfasts');
    const facts = isByLaw(main.DiscountKind) ? lineFacts(main) : plainLine(lineFacts(main));
    const listed = new Map(extrasOf(room, rate, next.ExtraBed, next.ExtraBreakfast).map((extra) => [extra.Kind, extra]));
    for (const [kind, line] of Object.entries(now)) {
      if ((line?.Qty ?? 0) === next[kind]) continue;
      if (line) steps.push(...undoLine(line, ctx, reason));
      if (next[kind] > 0) steps.push(line ? replacement(line, ctx, { Qty: next[kind] }) : newLine(ctx, withRates({ ...facts, BusinessDate: night.Night, ...listed.get(kind) }, tax)));
    }
  }
  if (steps.length === 0) fail('Nothing was changed.', 'extraBeds');
  return changed(store, folio, steps, ctx, { nights: nights.length });
}
