// What happens to a booking after it is made: check in, check out, cancel, no show, longer, shorter, another room.
import {
  STEP_LIMIT, addDays, clockDay, command, datedText, dayFrom, dayOf, dayText, daysBetween, dec, fail, getBooking, isBlank, later, listAll, loadFolio, mayApprove, mustBe, nowText, openDay, peso,
  reasonOf, sleptIn, stayOf, stored, sumOf, today,
} from './common.mjs';
import { approval, billOf, changeText, note } from './approvals.mjs';
import { madeFrom } from './deductions.mjs';
import { changeState, holdNight, releaseNight } from './history.mjs';
import { enterRooms, leaveRooms } from './keys.mjs';
import { following, newLine, postingDay, standing, strayCharges, undoLine, withRates } from './lines.mjs';
import { owedOn } from './money.mjs';
import { priceAll, roomLineText } from './booking.mjs';
import { MOST_NIGHTS, getRoom, heldOn, markRoom, mustBeFree, mustBeReady, nightsOf, priceOn, rateFor, rateOfNight, roomState, staffOf } from './rooms.mjs';
import { taxTable } from './tax.mjs';
import { unchargedNights, unchargedText } from './uncharged.mjs';

const END_IN_PARTS = 'This bill has too many nights to end in one step. Take rooms off it one by one, or make the stay shorter a few nights at a time, then try again.';
const LONGER_IN_PARTS = 'These are too many nights for one step. Choose an earlier day first, then make the stay longer again.';
const SHORTER_IN_PARTS = 'These are too many nights for one step. Choose a later day first, then make the stay shorter again.';

export async function checkIn(store, input, ctx) {
  const { booking, nights } = await loadFolio(store, input.booking);
  mustBe(booking, ['Reserved']);
  const { arrival, departure } = stayOf({ booking, nights });
  const day = clockDay(ctx);
  if (arrival > day) fail(`This booking starts on ${dayText(arrival)}. Book the earlier nights first.`, 'booking');
  if (departure <= today(ctx)) fail(`This booking ended on ${dayText(departure)}. Mark it as a no show and make a new one.`, 'booking');
  const rooms = await Promise.all(roomsOn(nights, later(arrival, today(ctx))).map((id) => getRoom(store, id)));
  await mustBeReady(store, rooms);
  const entering = [...new Map(nights.filter((n) => rooms.some((r) => r.id === n.Room) && n.Night === later(arrival, today(ctx))).map((n) => [n.Room, n])).values()];
  const { steps, first } = await enterRooms(store, ctx, { booking: booking.id, nights: entering });
  return command(ctx, [...steps, changeState(ctx, booking, 'CheckIn', 'InHouse', { ActualIn: nowText(ctx), Staying: true, RoomTaken: first, IdShown: input.idShown })], { id: booking.id, booking: booking.id, rooms: rooms.map((r) => r.Code) });
}

const roomsOn = (nights, day) => [...new Set(nights.filter((n) => n.Night === day).map((n) => n.Room))];

/** Steps that give up nights and take away their charges. */
export function dropNights(folio, dropped, ctx, reason) {
  const ids = new Set(dropped.map((n) => n.id));
  const charges = standing(folio.lines).filter((line) => ids.has(line.RoomNight));
  const lines = [...charges, ...madeFrom(folio.lines, charges)];
  return { lines, steps: [...dropped.map((n) => releaseNight(ctx, n)), ...lines.flatMap((line) => undoLine(line, ctx, reason))] };
}

/** What is owed once these lines are gone. Voiding and taking back come to the same total. */
export const owedWithout = (folio, gone) => owedOn(folio.lines.filter((line) => !gone.includes(line)), folio.payments);

export async function checkOut(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  const { booking, nights } = folio;
  mustBe(booking, ['InHouse'], booking.state === 'Reserved' ? 'Check the guest in first.' : '');
  const day = clockDay(ctx);
  // Someone who comes and goes on one day has used the room, so the first night stays.
  const unused = nights.filter((n) => n.Night > nights[0].Night && (n.isDay ? n.Night > day : n.Night >= day));
  const dropped = dropNights(folio, unused, ctx, 'Left early');
  const owed = owedWithout(folio, dropped.lines);
  const balanceNote = String(input.balanceNote ?? '').trim();
  const free = await unchargedText(store, await unchargedNights(store, nights.filter((n) => !unused.includes(n)), folio.lines));
  const open = mustBeSettled(owed, free, balanceNote, mayApprove(store, ctx) || !isBlank(input.approvedBy));

  const out = { ActualOut: nowText(ctx), Staying: false, BalanceNote: balanceNote || booking.BalanceNote };
  const steps = [...dropped.steps, ...await leaveRooms(store, ctx, booking.id)];
  if (open) {
    const who = await approval(store, input, ctx, 'Checking out with an amount open');
    const agreed = who.approve({ action: 'CheckOut', subject: booking.id, amount: owed.balance.max(0), reason: balanceNote });
    steps.push(agreed, note(ctx, { action: 'Checked out with an amount open', ...billOf(booking), detail: open, reason: balanceNote }, { ...who, approval: agreed }));
    out.Approval = agreed.id;
  }
  steps.push(changeState(ctx, booking, 'CheckOut', 'CheckedOut', out, day));
  const toClean = await roomsToClean(store, booking, nights.filter((n) => !unused.includes(n)), day);
  steps.push(...toClean.map((room) => markRoom(ctx, room, 'Dirty', { Note: 'Guest checked out' })));
  return command(ctx, steps, { id: booking.id, booking: booking.id, nightsReleased: unused.length, balance: stored(owed.balance), depositHeld: stored(owed.depositHeld) }, END_IN_PARTS);
}

/** Gives what is still open in words, or nothing when all is settled. */
function mustBeSettled({ balance, depositHeld }, free, given, approver) {
  const owing = balance.cmp(0) > 0 && `${peso(balance)} is still owed. Take the payment first.`;
  const over = balance.cmp(0) < 0 && `${peso(balance.neg())} was paid too much. Give it back first.`;
  const held = depositHeld.cmp(0) > 0 && `${peso(depositHeld)} of the deposit is still held. Use it or return it first.`;
  const problem = [held, owing, over, ...free].filter(Boolean).join(' ');
  if (!problem) return '';
  if (given && approver) return [`Balance ${peso(balance)}, deposit held ${peso(depositHeld)}.`, ...free].join(' ');
  return fail(given ? `${problem} Only the owner or a supervisor can check out with an amount open.` : problem, 'balanceNote');
}

/** Rooms used and not cleaned since. A room or hall given up earlier, or a bill opened again, must not send anyone to a room with a new guest. */
async function roomsToClean(store, booking, used, day) {
  const lastOf = new Map(used.map((n) => [n.Room, n.Night]));
  const last = [...lastOf.values()].sort().at(-1);
  const isNew = (night) => !booking.ActualOut || night >= dayOf(booking.ActualOut);
  const rooms = [...lastOf].filter(([, night]) => isNew(night));
  const earlier = rooms.filter(([, night]) => night < last);
  if (earlier.length === 0) return rooms.map(([room]) => room);
  const [states, tonight] = await Promise.all([Promise.all(earlier.map(([room]) => roomState(store, room))), heldOn(store, earlier.map(([room]) => room), [addDays(day, -1), day])]);
  const others = new Set(tonight.filter((n) => n.Booking !== booking.id).map((n) => n.Room));
  const untouched = earlier.filter(([room, night], i) => !others.has(room) && (!states[i] || dayOf(states[i].At) <= night));
  return [...rooms.filter(([, night]) => night === last), ...untouched].map(([room]) => room);
}

async function endBooking(store, input, ctx, name, what) {
  const folio = await loadFolio(store, input.booking);
  const { booking, nights } = folio;
  mustBe(booking, ['Reserved'], booking.state === 'InHouse' ? 'Check the guest out instead.' : '');
  if (name === 'MarkNoShow' && stayOf({ booking, nights }).arrival > today(ctx)) fail('The guest is not due yet.', 'booking');
  const reason = reasonOf(input, what);
  const lines = standing(folio.lines).filter((line) => !line.Sale);
  const steps = [
    ...nights.map((n) => releaseNight(ctx, n)), ...lines.flatMap((line) => undoLine(line, ctx, reason)),
    changeState(ctx, booking, name, name === 'Cancel' ? 'Cancelled' : 'NoShow', { EndReason: reason, Key: booking.id, ...lastDates(booking, nights) }),
    await endNote(store, ctx, { booking, nights, lines, action: name === 'Cancel' ? 'Booking cancelled' : 'No show', reason }),
  ];
  const owed = owedWithout(folio, lines);
  if (owed.balance.cmp(0) > 0) fail(`${peso(owed.balance)} is still open on this booking. Take the payment, or void the sale at the till first.`, 'booking');
  const warnings = [
    owed.depositHeld.cmp(0) > 0 && `${peso(owed.depositHeld)} of deposit is still held. Return it, or charge a fee and use it.`,
    owed.balance.cmp(0) < 0 && `${peso(owed.balance.neg())} was already paid. Give it back.`,
  ].filter(Boolean);
  return command(ctx, steps, { id: booking.id, booking: booking.id, nightsReleased: nights.length, balance: stored(owed.balance), depositHeld: stored(owed.depositHeld), warnings }, END_IN_PARTS);
}

/** The nights are given up, so the booking itself has to say which dates it had at the end. They are only written when they are not the first ones. */
function lastDates(booking, nights) {
  const { arrival, departure } = stayOf({ booking, nights });
  return arrival === booking.Arrival && departure === booking.Departure ? {} : { Arrival: arrival, Departure: departure };
}

async function endNote(store, ctx, { booking, nights, lines, action, reason }) {
  const { arrival, departure } = stayOf({ booking, nights });
  const detail = `${datedText(arrival)} to ${datedText(departure)}${changeText(sumOf(lines, 'LineTotal').neg())}`;
  return note(ctx, { action, ...billOf(booking), detail, reason }, { staff: await staffOf(store, ctx) });
}

export const cancelBooking = (store, input, ctx) => endBooking(store, input, ctx, 'Cancel', 'cancelling');
export const markNoShow = (store, input, ctx) => endBooking(store, input, ctx, 'MarkNoShow', 'the no show');

export async function reopenBooking(store, input, ctx) {
  const booking = await getBooking(store, input.booking);
  mustBe(booking, ['CheckedOut'], 'Only a booking that is checked out can be opened again.');
  if (!mayApprove(store, ctx)) fail('Only the owner or a supervisor can open a booking again.', 'booking');
  const reason = reasonOf(input, 'opening it again');
  const kept = note(ctx, { action: 'Bill opened again', ...billOf(booking), reason }, await approval(store, {}, ctx, 'Opening a booking again'));
  return command(ctx, [changeState(ctx, booking, 'Reopen', 'InHouse', { BalanceNote: reason, Staying: true }), kept], { id: booking.id, booking: booking.id });
}

/** The rooms this change is about, when the clerk chose some: { rooms: [ids] }. */
function chosenRooms(folio, input) {
  if (input.rooms === undefined || input.rooms === null) return null;
  const chosen = [...new Set([input.rooms].flat())];
  if (chosen.length === 0) fail('Choose at least one room.', 'rooms');
  if (chosen.some((id) => !folio.nights.some((night) => night.Room === id))) fail('One of these rooms is not on this booking. Choose again.', 'rooms');
  return chosen;
}

/** The last night of each room that stays longer: of all rooms of the last night, or of the ones that were chosen. */
async function lastNightsOf(store, folio, chosen, ctx) {
  const slept = sleptIn(folio.nights);
  if (!chosen) return slept.filter((night) => night.Night === slept.map((n) => n.Night).sort().at(-1));
  const last = chosen.map((id) => folio.nights.filter((night) => night.Room === id).at(-1));
  const over = last.find((night) => addDays(night.Night, 1) < today(ctx));
  if (over) fail(`Room ${(await getRoom(store, over.Room)).Code} was given up on ${dayText(addDays(over.Night, 1))}. Add it to the booking again.`, 'rooms');
  return last;
}

/**
 * { booking, departure, rooms }. Adds nights at the price and discount of the last night, in the rooms of the last night, or in the chosen rooms from
 * the last night of each. A price that was agreed below the list is agreed again, because it was for the nights then.
 */
export async function extendStay(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved', 'InHouse'], 'A new stay needs a new booking.');
  const chosen = chosenRooms(folio, input);
  const departure = dayFrom(input.departure, 'departure', 'new departure');
  const all = await lastNightsOf(store, folio, chosen, ctx);
  const last = all.filter((night) => addDays(night.Night, 1) < departure);
  const until = all.map((night) => addDays(night.Night, 1)).sort().at(-1);
  if (last.length === 0) fail(`The stay already runs until ${dayText(until)}. Choose a later day.`, 'departure');
  if (last.some((night) => daysBetween(night.Night, departure) > MOST_NIGHTS + 1)) fail(`A stay can be made longer by at most ${MOST_NIGHTS} nights at a time.`, 'departure');
  const rooms = await Promise.all(last.map((night) => getRoom(store, night.Room, 'departure')));
  const daysOf = (night) => nightsOf(addDays(night.Night, 1), departure);
  for (const [i, night] of last.entries()) await mustBeFree(store, [rooms[i]], daysOf(night), 'departure');

  const tax = await taxTable(store);
  const nightly = await nightlyCharges(store, last, rooms, ctx);
  const steps = last.flatMap((from) => daysOf(from).flatMap((night) => {
    const held = ctx.id();
    return [
      holdNight(ctx, held, { Room: from.Room, Night: night, Booking: folio.booking.id, Hold: 'Guest', Rate: from.Rate, RateName: from.RateName, RateFrom: from.id, Breakfast: from.Breakfast, Note: from.Note }),
      ...nightly.get(from.id).map((facts) => newLine(ctx, withRates({ ...facts, Booking: folio.booking.id, RoomNight: held, Night: night, BusinessDate: postingDay(night, ctx) }, tax))),
    ];
  }));
  const change = await priceAll(store, steps);
  const which = chosen ? `, room ${rooms.map((room) => room.Code).join(', ')}` : '';
  const kept = note(ctx, { action: 'Stay made longer', ...billOf(folio.booking), detail: `Until ${datedText(departure)}, was ${datedText(until)}${which}${changeText(change)}`, reason: input.reason }, { staff: await staffOf(store, ctx) });
  const nights = steps.filter((step) => step.contentType === 'roomNight').length;
  return command(ctx, [...steps, kept], { id: folio.booking.id, booking: folio.booking.id, nights, departure, change }, LONGER_IN_PARTS);
}

const BY_NIGHT = ['Room', 'Function', 'ExtraBed', 'ExtraBreakfast'];

/** What each of these nights costs, wherever it was charged: someone else may be paying for it. A night without a room charge costs what the list says. */
export async function nightlyCharges(store, nights, rooms, ctx) {
  const found = await Promise.all(nights.map(async (night, i) => {
    const posted = await listAll(store, 'folioLine', { where: { RoomNight: night.id }, state: 'Posted' });
    const lines = standing(posted).filter((line) => BY_NIGHT.includes(line.Kind));
    const facts = lines.map((line) => following(line, ctx));
    if (lines.some((line) => ['Room', 'Function'].includes(line.Kind))) return [night.id, facts];
    const [rate, type] = await Promise.all([rateOfNight(store, night), store.get(rooms[i].RoomType)]);
    const Kind = type.data.Use === 'Function' ? 'Function' : 'Room';
    return [night.id, [{ Kind, Room: night.Room, Qty: 1, UnitPrice: priceOn(rate, night.Breakfast).toNumber(), Description: roomLineText(rooms[i], rate.Name, night.Breakfast) }, ...facts]];
  }));
  return new Map(found);
}

/** { booking, departure, rooms }: all rooms leave on that day, or only the chosen ones. */
export async function shortenStay(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved', 'InHouse']);
  const chosen = chosenRooms(folio, input);
  const own = chosen ? folio.nights.filter((night) => chosen.includes(night.Room)) : folio.nights;
  const stay = stayOf({ booking: folio.booking, nights: own });
  const departure = dayFrom(input.departure, 'departure', 'new departure');
  if (departure >= stay.departure) fail(`The stay already ends on ${dayText(stay.departure)}. Choose an earlier day.`, 'departure');
  if (departure <= stay.arrival) fail(chosen ? 'At least one night must stay. Take the room off the booking instead.' : 'At least one night must stay. Cancel the booking instead.', 'departure');
  const first = folio.booking.state === 'InHouse' ? clockDay(ctx) : today(ctx);
  if (departure < first) fail(`Nights that are over cannot be given up. The earliest day to leave is ${dayText(first)}.`, 'departure');
  const hasRoom = own.some((n) => !n.isDay);
  const unused = own.filter((n) => (n.isDay && hasRoom ? n.Night > departure : n.Night >= departure));
  const left = folio.nights.filter((night) => !unused.includes(night));
  const open = openDay(left);
  if (open && !openDay(folio.nights)) fail(`Nobody would have a room on ${dayText(open)}. Choose the other rooms too, or another day.`, 'rooms');
  const dropped = dropNights(folio, unused, ctx, 'Stay made shorter');
  const { balance } = owedWithout(folio, dropped.lines);
  const warnings = [...(balance.cmp(0) < 0 ? [`${peso(balance.neg())} was paid too much. Give it back.`] : []), ...strayCharges(folio.lines, left, ctx)];
  const codes = chosen ? (await Promise.all(chosen.map((id) => getRoom(store, id)))).map((room) => room.Code) : [];
  const detail = `Until ${datedText(departure)}, was ${datedText(stay.departure)}${chosen ? `, room ${codes.join(', ')}` : ''}${changeText(sumOf(dropped.lines, 'LineTotal').neg())}`;
  const kept = note(ctx, { action: 'Stay made shorter', ...billOf(folio.booking), detail, reason: input.reason }, { staff: await staffOf(store, ctx) });
  return command(ctx, [...dropped.steps, kept], { id: folio.booking.id, booking: folio.booking.id, nightsReleased: unused.length, departure, balance: stored(balance), warnings }, SHORTER_IN_PARTS);
}

/** Moves the nights from a day on to another room. Nights already slept stay where they were. */
export async function moveRoom(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved', 'InHouse']);
  const [fromRoom, toRoom] = await Promise.all([getRoom(store, input.fromRoom, 'fromRoom'), getRoom(store, input.toRoom, 'toRoom')]);
  if (fromRoom.id === toRoom.id) fail('Choose another room than the one they are in.', 'toRoom');
  const from = later(isBlank(input.from) ? today(ctx) : dayFrom(input.from, 'from', 'first'), stayOf(folio).arrival);
  if (from < today(ctx)) fail('Nights that are over cannot be moved.', 'from');
  const moving = folio.nights.filter((n) => n.Room === fromRoom.id && n.Night >= from);
  if (moving.length === 0) fail(`The guest has no nights in room ${fromRoom.Code} from ${dayText(from)}.`, 'fromRoom');
  await mustBeFree(store, [toRoom], moving.map((n) => n.Night), 'toRoom');
  const inHouseNow = folio.booking.state === 'InHouse' && moving[0].Night <= clockDay(ctx);
  if (inHouseNow) await mustBeReady(store, [toRoom]);

  const [tax, rate] = await Promise.all([taxTable(store), input.keepPrice ? null : rateFor(store, toRoom, input.rate)]);
  const current = standing(folio.lines);
  const moved = moving.map((night) => moveNight({ night, toRoom, rate, tax, lines: current.filter((line) => line.RoomNight === night.id) }, ctx));
  const steps = moved.flat();
  if (inHouseNow) {
    const entered = steps.find((s) => s.contentType === 'roomNight');
    const { steps: keys } = await enterRooms(store, ctx, { booking: folio.booking.id, nights: [{ ...entered.data, id: entered.id }] });
    steps.push(...await leaveRooms(store, ctx, folio.booking.id, fromRoom.id), ...keys);
  }
  if (inHouseNow) steps.push(markRoom(ctx, fromRoom.id, 'Dirty', { Note: `Guest moved to room ${toRoom.Code}` }));
  if (input.keepPrice && fromRoom.RoomType !== toRoom.RoomType) steps.push(await otherTypeNote(store, input, ctx, { folio, fromRoom, toRoom, nights: moving.length }));
  return command(ctx, steps, { id: folio.booking.id, booking: folio.booking.id, nights: moving.length, from: moving[0].Night }, movedInParts(moving, moved, from));
}

/** The usual price of such a night is that of the old room, so only this tells the owner of a better room for the same money. */
async function otherTypeNote(store, input, ctx, { folio, fromRoom, toRoom, nights }) {
  const who = await approval(store, input, ctx, 'Keeping the price in a room of another type');
  return note(ctx, { action: 'Room of another type at the same price', ...billOf(folio.booking), detail: `From room ${fromRoom.Code} to ${toRoom.Code}, ${nights} ${nights === 1 ? 'night' : 'nights'}`, reason: input.reason }, who);
}

// The turn, the keys of both rooms, the room to clean and an approval.
const AROUND_A_MOVE = 10;

/** The last nights go first, so that the guest is never without a room in between. */
function movedInParts(moving, moved, from) {
  const most = Math.floor((STEP_LIMIT - AROUND_A_MOVE) / Math.max(...moved.map((steps) => steps.length)));
  const start = moving.at(-most)?.Night;
  return start && start > from ? `${moving.length} nights are too many to move in one step. Move the nights from ${dayText(start)} on first, then the ones before.` : undefined;
}

function moveNight({ night, toRoom, rate, tax, lines }, ctx) {
  const held = ctx.id();
  const reason = `Moved to room ${toRoom.Code}`;
  const name = rate?.Name ?? night.RateName;
  return [
    releaseNight(ctx, night),
    holdNight(ctx, held, { Room: toRoom.id, Night: night.Night, Booking: night.Booking, Hold: 'Guest', Rate: rate?.id ?? night.Rate, RateName: name, RateFrom: rate ? null : night.id, Breakfast: night.Breakfast, Note: night.Note }),
    ...lines.flatMap((line) => {
      const isRoom = ['Room', 'Function'].includes(line.Kind);
      const facts = { ...following(line, ctx), Replaces: line.id, Room: toRoom.id, RoomNight: held, BusinessDate: postingDay(line.BusinessDate, ctx) };
      if (isRoom) facts.Description = roomLineText(toRoom, name, night.Breakfast);
      if (line.Kind === 'ExtraBed') facts.Description = `Extra bed, room ${toRoom.Code}`;
      if (rate && isRoom) facts.UnitPrice = priceOn(rate, night.Breakfast).toNumber();
      if (line.Kind === 'ExtraBreakfast') facts.Description = `Extra breakfast, room ${toRoom.Code}`;
      if (rate && ['ExtraBed', 'ExtraBreakfast'].includes(line.Kind) && !isBlank(rate[line.Kind])) facts.UnitPrice = dec(rate[line.Kind]).toNumber();
      return [...undoLine(line, ctx, reason), newLine(ctx, withRates(facts, tax))];
    }),
  ];
}
