// What happens to a booking after it is made: check in, check out, cancel, no show, longer, shorter, another room.
import {
  addDays, command, create, dayFrom, dayOf, dayText, daysBetween, dec, fail, getBooking, isBlank, later, loadFolio, mayApprove, mustBe, nowText, peso,
  reasonOf, sleptIn, stayOf, stored, today, transition,
} from './common.mjs';
import { approval, billOf, note } from './approvals.mjs';
import { lineFacts, newLine, postingDay, standing, undoLine, withRates } from './lines.mjs';
import { owedOn } from './money.mjs';
import { roomLineText } from './booking.mjs';
import { getRoom, heldOn, markRoom, mustBeFree, mustBeReady, nightsOf, priceOn, rateFor, roomState } from './rooms.mjs';
import { taxTable } from './tax.mjs';

const TOO_LONG = 'This changes too many nights at once. Shorten the stay first, then make it longer again.';

export async function checkIn(store, input, ctx) {
  const { booking, nights } = await loadFolio(store, input.booking);
  mustBe(booking, ['Reserved']);
  const { arrival, departure } = stayOf({ booking, nights });
  const day = clockDay(ctx);
  if (arrival > day) fail(`This booking starts on ${dayText(arrival)}. Book the earlier nights first.`, 'booking');
  if (departure <= today(ctx)) fail(`This booking ended on ${dayText(departure)}. Mark it as a no show and make a new one.`, 'booking');
  const rooms = await Promise.all(roomsOn(nights, later(arrival, today(ctx))).map((id) => getRoom(store, id)));
  await mustBeReady(store, rooms);
  return command(ctx, [transition(booking.id, 'CheckIn', { ActualIn: nowText(ctx), Staying: true, IdShown: input.idShown })], { id: booking.id, booking: booking.id, rooms: rooms.map((r) => r.Code) });
}

/** After midnight the clock is a day ahead of a shift that is still open, and that night has been slept. */
export const clockDay = (ctx) => later(today(ctx), dayOf(ctx.now));

const roomsOn = (nights, day) => [...new Set(nights.filter((n) => n.Night === day).map((n) => n.Room))];

/** Steps that give up nights and take away their charges. */
export function dropNights(folio, dropped, ctx, reason) {
  const ids = new Set(dropped.map((n) => n.id));
  const lines = standing(folio.lines).filter((line) => ids.has(line.RoomNight));
  return { lines, steps: [...dropped.map((n) => transition(n.id, 'Release')), ...lines.flatMap((line) => undoLine(line, ctx, reason))] };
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
  const open = mustBeSettled(owed, balanceNote, mayApprove(store, ctx) || !isBlank(input.approvedBy));

  const steps = [...dropped.steps, transition(booking.id, 'CheckOut', { ActualOut: nowText(ctx), Staying: false, BalanceNote: balanceNote || booking.BalanceNote })];
  if (open) steps.push(note(ctx, { action: 'Checked out with an amount open', ...billOf(booking), detail: open, reason: balanceNote }, await approval(store, input, ctx, 'Checking out with an amount open')));
  const toClean = await roomsToClean(store, booking, nights.filter((n) => !unused.includes(n)), day);
  steps.push(...toClean.map((room) => markRoom(ctx, room, 'Dirty', { Note: 'Guest checked out' })));
  return command(ctx, steps, { id: booking.id, booking: booking.id, nightsReleased: unused.length, balance: stored(owed.balance), depositHeld: stored(owed.depositHeld) }, TOO_LONG);
}

/** Gives what is still open in words, or nothing when all is settled. */
function mustBeSettled({ balance, depositHeld }, given, approver) {
  const owing = balance.cmp(0) > 0 && `${peso(balance)} is still owed. Take the payment first.`;
  const over = balance.cmp(0) < 0 && `${peso(balance.neg())} was paid too much. Give it back first.`;
  const held = depositHeld.cmp(0) > 0 && `${peso(depositHeld)} of the deposit is still held. Use it or return it first.`;
  const problem = [held, owing, over].filter(Boolean).join(' ');
  if (!problem) return '';
  if (given && approver) return `Balance ${peso(balance)}, deposit held ${peso(depositHeld)}`;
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
  const [states, tonight] = await Promise.all([Promise.all(earlier.map(([room]) => roomState(store, room))), heldOn(store, [addDays(day, -1), day])]);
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
  const lines = standing(folio.lines);
  const steps = [
    ...nights.map((n) => transition(n.id, 'Release')), ...lines.flatMap((line) => undoLine(line, ctx, reason)),
    transition(booking.id, name, { EndReason: reason }),
  ];
  const owed = owedWithout(folio, lines);
  const warnings = [
    owed.depositHeld.cmp(0) > 0 && `${peso(owed.depositHeld)} of deposit is still held. Return it, or charge a fee and use it.`,
    owed.balance.cmp(0) < 0 && `${peso(owed.balance.neg())} was already paid. Give it back.`,
  ].filter(Boolean);
  return command(ctx, steps, { id: booking.id, booking: booking.id, nightsReleased: nights.length, balance: stored(owed.balance), depositHeld: stored(owed.depositHeld), warnings }, TOO_LONG);
}

export const cancelBooking = (store, input, ctx) => endBooking(store, input, ctx, 'Cancel', 'cancelling');
export const markNoShow = (store, input, ctx) => endBooking(store, input, ctx, 'MarkNoShow', 'the no show');

export async function reopenBooking(store, input, ctx) {
  const booking = await getBooking(store, input.booking);
  mustBe(booking, ['CheckedOut'], 'Only a booking that is checked out can be opened again.');
  if (!mayApprove(store, ctx)) fail('Only the owner or a supervisor can open a booking again.', 'booking');
  const reason = reasonOf(input, 'opening it again');
  const kept = note(ctx, { action: 'Bill opened again', ...billOf(booking), reason }, await approval(store, input, ctx, 'Opening a booking again'));
  return command(ctx, [transition(booking.id, 'Reopen', { BalanceNote: reason, Staying: true }), kept], { id: booking.id, booking: booking.id });
}

/** Adds nights in the room of the last night, at that night's price and discount. */
export async function extendStay(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved', 'InHouse'], 'A new stay needs a new booking.');
  const slept = sleptIn(folio.nights);
  const until = addDays(slept.map((n) => n.Night).sort().at(-1), 1);
  const departure = dayFrom(input.departure, 'departure', 'new departure');
  if (departure <= until) fail(`The stay already runs until ${dayText(until)}. Choose a later day.`, 'departure');
  if (daysBetween(until, departure) > 45) fail('A stay can be made longer by at most 45 nights at a time.', 'departure');
  const last = slept.filter((n) => n.Night === addDays(until, -1));
  const days = nightsOf(until, departure);
  const rooms = await Promise.all(last.map((n) => getRoom(store, n.Room, 'departure')));
  await mustBeFree(store, rooms, days, 'departure');

  const tax = await taxTable(store);
  const current = standing(folio.lines);
  const steps = days.flatMap((night) => last.flatMap((from) => {
    const held = ctx.id();
    const lines = current.filter((line) => line.RoomNight === from.id && ['Room', 'Function', 'ExtraBed', 'ExtraBreakfast'].includes(line.Kind));
    return [
      create('roomNight', held, { Room: from.Room, Night: night, Booking: folio.booking.id, Hold: 'Guest', Rate: from.Rate, RateName: from.RateName, Breakfast: from.Breakfast }),
      ...lines.map((line) => newLine(ctx, withRates({ ...lineFacts(line), BasedOn: line.id, RoomNight: held, Night: night, BusinessDate: postingDay(night, ctx) }, tax))),
    ];
  }));
  return command(ctx, steps, { id: folio.booking.id, booking: folio.booking.id, nights: days.length * last.length, departure }, TOO_LONG);
}

export async function shortenStay(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved', 'InHouse']);
  const stay = stayOf(folio);
  const departure = dayFrom(input.departure, 'departure', 'new departure');
  if (departure >= stay.departure) fail(`The stay already ends on ${dayText(stay.departure)}. Choose an earlier day.`, 'departure');
  if (departure <= stay.arrival) fail('At least one night must stay. Cancel the booking instead.', 'departure');
  if (departure < today(ctx)) fail('Nights that are over cannot be given up. Correct the charge instead.', 'departure');
  const hasRoom = folio.nights.some((n) => !n.isDay);
  const unused = folio.nights.filter((n) => (n.isDay && hasRoom ? n.Night > departure : n.Night >= departure));
  const dropped = dropNights(folio, unused, ctx, 'Stay made shorter');
  const { balance } = owedWithout(folio, dropped.lines);
  const warnings = balance.cmp(0) < 0 ? [`${peso(balance.neg())} was paid too much. Give it back.`] : [];
  return command(ctx, dropped.steps, { id: folio.booking.id, booking: folio.booking.id, nightsReleased: unused.length, departure, balance: stored(balance), warnings }, TOO_LONG);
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
  const steps = moving.flatMap((night) => moveNight({ night, toRoom, rate, tax, lines: current.filter((line) => line.RoomNight === night.id) }, ctx));
  if (inHouseNow) steps.push(markRoom(ctx, fromRoom.id, 'Dirty', { Note: `Guest moved to room ${toRoom.Code}` }));
  return command(ctx, steps, { id: folio.booking.id, booking: folio.booking.id, nights: moving.length, from: moving[0].Night }, TOO_LONG);
}

function moveNight({ night, toRoom, rate, tax, lines }, ctx) {
  const held = ctx.id();
  const reason = `Moved to room ${toRoom.Code}`;
  const name = rate?.Name ?? night.RateName;
  return [
    transition(night.id, 'Release'),
    create('roomNight', held, { Room: toRoom.id, Night: night.Night, Booking: night.Booking, Hold: 'Guest', Rate: rate?.id ?? night.Rate, RateName: name, Breakfast: night.Breakfast }),
    ...lines.flatMap((line) => {
      const isRoom = ['Room', 'Function'].includes(line.Kind);
      const facts = { ...lineFacts(line), BasedOn: line.id, Room: toRoom.id, RoomNight: held, BusinessDate: postingDay(line.BusinessDate, ctx) };
      if (isRoom) facts.Description = roomLineText(toRoom, name, night.Breakfast);
      if (line.Kind === 'ExtraBed') facts.Description = `Extra bed, room ${toRoom.Code}`;
      if (rate && isRoom) facts.UnitPrice = priceOn(rate, night.Breakfast).toNumber();
      if (line.Kind === 'ExtraBreakfast') facts.Description = `Extra breakfast, room ${toRoom.Code}`;
      if (rate && ['ExtraBed', 'ExtraBreakfast'].includes(line.Kind) && !isBlank(rate[line.Kind])) facts.UnitPrice = dec(rate[line.Kind]).toNumber();
      return [...undoLine(line, ctx, reason), newLine(ctx, withRates(facts, tax))];
    }),
  ];
}
