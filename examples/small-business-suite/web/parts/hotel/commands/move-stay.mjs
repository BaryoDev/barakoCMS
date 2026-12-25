// Other dates for a booking whose guest has not come yet. The nights given up and the nights taken are one batch, so nobody is without a room in between.
import {
  addDays, command, dayFrom, dayText, daysBetween, dec, fail, isBlank, loadFolio, mustBe, openDay, peso, sleptIn, stayOf, stored, sumOf, today,
} from './common.mjs';
import { billOf, changeText, note } from './approvals.mjs';
import { priceAll, roomLineText } from './booking.mjs';
import { holdNight, linesOf } from './history.mjs';
import { newLine, postingDay, strayCharges, withRates } from './lines.mjs';
import { MOST_NIGHTS, getRoom, mustBeFree, nightsOf, priceOn, rateFor, rateOfNight, staffOf } from './rooms.mjs';
import { dropNights, nightlyCharges, owedWithout } from './stay.mjs';
import { taxTable } from './tax.mjs';

const TOO_MANY = 'These are too many nights to move in one step. Move one room at a time, or make the stay shorter first and longer again afterwards.';
const HERE = 'The guest is here already. Make the stay longer or shorter instead.';
const IS_ROOM = ['Room', 'Function'];
const noGuests = (room, day) => `${room ? `Room ${room.Code}` : 'The function room'} would be used on ${dayText(day)}, when the guests are not here. Move or take off this room first.`;
const spanText = ({ arrival, departure }) => `${dayText(arrival)} to ${dayText(departure)}`;

/**
 * { booking, arrival, departure, room, rate, keepPrice }. Without a departure the stay keeps its number of nights. With `room` only that room moves.
 * New nights at the list price take the list as it is now, unless keepPrice says otherwise. An agreed price or discount goes along and is agreed again.
 */
export async function moveStay(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved'], folio.booking.state === 'InHouse' ? HERE : '');
  if (folio.nights.length === 0) fail('This booking holds no nights. Make a new booking.', 'arrival');
  const own = isBlank(input.room) ? folio.nights : folio.nights.filter((night) => night.Room === input.room);
  const rooms = new Map((await Promise.all([...new Set(own.map((night) => night.Room)), ...(isBlank(input.room) ? [] : [input.room])].map((id) => getRoom(store, id, 'room')))).map((room) => [room.id, room]));
  if (own.length === 0) fail(`Room ${rooms.get(input.room).Code} is not on this booking.`, 'room');
  const was = { ...stayOf({ booking: folio.booking, nights: own }), isHallOnly: sleptIn(own).some((night) => night.isDay) };
  const wanted = datesFrom(input, was, ctx);

  const plans = [...rooms.values()].map((room) => planFor(room, own.filter((night) => night.Room === room.id), was, wanted));
  const dropped = plans.flatMap((plan) => plan.dropped);
  const fresh = plans.flatMap((plan) => plan.fresh);
  if (dropped.length + fresh.length === 0) fail('The stay already has these dates.', 'arrival');
  const nights = [...folio.nights.filter((night) => !dropped.includes(night)), ...fresh.map(({ day, from }) => ({ ...from, Night: day }))];
  mustHoldTogether(folio.nights, nights, rooms);
  for (const { room, fresh: days } of plans) await mustBeFree(store, [room], days.map(({ day }) => day), 'arrival');

  const now = stayOf({ booking: folio.booking, nights });
  const off = dropNights(folio, dropped, ctx, 'Dates changed');
  const added = await freshNights(store, input, ctx, { booking: folio.booking.id, fresh, rooms });
  markMoved(off.steps, added, now.arrival);
  const change = dec(await priceAll(store, added)).sub(sumOf(off.lines, 'LineTotal'));
  const balance = owedWithout(folio, []).balance.add(change);
  const about = isBlank(input.room) ? spanText(now) : `Room ${rooms.get(input.room).Code}: ${spanText(wanted)}`;
  const kept = note(ctx, { action: 'Dates changed', ...billOf(folio.booking), detail: `${about}, was ${spanText(was)}${changeText(change)}`, reason: input.reason }, { staff: await staffOf(store, ctx) });
  return command(ctx, [...off.steps, ...added, kept], {
    id: folio.booking.id, booking: folio.booking.id, arrival: now.arrival, departure: now.departure, nights: daysBetween(now.arrival, now.departure),
    change: stored(change), balance: stored(balance), warnings: [...warningsOf(balance, off.lines), ...strayCharges(folio.lines, nights, ctx)],
  }, TOO_MANY);
}

function datesFrom(input, was, ctx) {
  const arrival = isBlank(input.arrival) ? was.arrival : dayFrom(input.arrival, 'arrival', 'arrival');
  const departure = isBlank(input.departure) ? addDays(arrival, Math.max(1, daysBetween(was.arrival, was.departure))) : dayFrom(input.departure, 'departure', 'departure');
  if (arrival < today(ctx)) fail(`${dayText(arrival)} is already over. Choose today or a later day.`, 'arrival');
  if (departure <= arrival) fail('The guest must leave after the day they arrive.', 'departure');
  if (daysBetween(arrival, departure) > Math.max(MOST_NIGHTS, daysBetween(was.arrival, was.departure))) fail(`A stay can be moved to at most ${MOST_NIGHTS} nights at a time.`, 'departure');
  return { arrival, departure };
}

/**
 * The nights of one room under the new dates: { room, dropped, fresh: [{ day, from }] }. A room for the whole stay gets all the new days. One for a
 * part of it, and a hall beside the rooms, moves by the same number of days as the arrival. The last room of the stay stays the last one.
 */
function planFor(room, own, was, wanted) {
  const by = daysBetween(was.arrival, wanted.arrival);
  const isHall = own[0].isDay && !was.isHallOnly;
  const shifted = own.map((night) => addDays(night.Night, by));
  const lastDay = addDays(was.departure, -1);
  const more = !isHall && own.some((night) => night.Night === lastDay) ? nightsOf(addDays(was.departure, by), wanted.departure) : [];
  const days = [...shifted, ...more].filter((day) => isHall || day < wanted.departure);
  const outside = isHall && days.find((day) => day < wanted.arrival || day > wanted.departure);
  if (outside) fail(noGuests(room, outside), 'room');
  const held = new Map(own.map((night) => [night.Night, night]));
  return {
    room, dropped: own.filter((night) => !days.includes(night.Night)),
    fresh: days.map((day, i) => ({ day, from: own[Math.min(i, own.length - 1)] })).filter(({ day }) => !held.has(day)),
  };
}

/** The guests need a bed for every night between the first and the last, and a hall on a day they are here. */
function mustHoldTogether(before, after, rooms) {
  const open = openDay(after);
  if (open && !openDay(before)) fail(`Nobody would have a room on ${dayText(open)}. Move all rooms together, or choose dates that follow each other.`, 'arrival');
  const { arrival, departure } = stayOf({ booking: {}, nights: sleptIn(after) });
  const hall = after.find((night) => night.isDay && (night.Night < arrival || night.Night > departure));
  if (hall) fail(noGuests(rooms.get(hall.Room), hall.Night), 'room');
}

/** The nights taken and what they cost, each like the night it stands for. */
async function freshNights(store, input, ctx, { booking, fresh, rooms }) {
  const sources = [...new Set(fresh.map(({ from }) => from))];
  const [tax, charges] = await Promise.all([taxTable(store), nightlyCharges(store, sources, sources.map((night) => rooms.get(night.Room)), ctx)]);
  const rates = new Map(await Promise.all(sources.map(async (night) => [night, isBlank(input.rate) ? await rateOfNight(store, night) : await rateFor(store, rooms.get(night.Room), input.rate)])));
  return fresh.flatMap(({ day, from }) => {
    const [held, rate] = [ctx.id(), rates.get(from)];
    const about = { rate, room: rooms.get(from.Room), breakfast: Boolean(from.Breakfast), isNew: !isBlank(input.rate), keepPrice: Boolean(input.keepPrice) };
    return [
      holdNight(ctx, held, { Room: from.Room, Night: day, Booking: booking, Hold: 'Guest', Rate: rate.id, RateName: rate.Name, RateFrom: from.Rate === rate.id ? from.id : null, Breakfast: from.Breakfast, Note: from.Note }),
      ...charges.get(from.id).map((facts) => newLine(ctx, withRates({ ...facts, ...pricedNow(ctx, facts, about), Booking: booking, RoomNight: held, Night: day, BusinessDate: postingDay(day, ctx) }, tax))),
    ];
  });
}

/** A night at the list price is booked anew at the list of today. A price somebody agreed to, higher or lower, goes along. */
function pricedNow(ctx, facts, { rate, room, breakfast, isNew, keepPrice }) {
  const old = linesOf(ctx).get(facts.BasedOn);
  const listed = IS_ROOM.includes(facts.Kind) ? priceOn(rate, breakfast) : isBlank(rate[facts.Kind]) ? null : dec(rate[facts.Kind]);
  if (!listed) return {};
  if (isNew) return { UnitPrice: listed.toNumber(), ...(IS_ROOM.includes(facts.Kind) && { Description: roomLineText(room, rate.Name, breakfast) }) };
  const wasListed = old?.AtList === 'yes' && (dec(old.UnitPrice).cmp(listed) <= 0 || dec(old.UnitPrice).eq(old.UsualPrice || 0));
  return wasListed && !keepPrice ? { UnitPrice: listed.toNumber() } : {};
}

/** One night of the batch says where the stay went, because the dates on the booking itself are never written again. */
function markMoved(off, added, arrival) {
  const step = added.find((one) => one.contentType === 'roomNight') ?? off.find((one) => one.transition === 'Release');
  step.data = { ...step.data, MovedTo: arrival };
}

function warningsOf(balance, gone) {
  const off = gone.filter((line) => line.Kind === 'Deduction');
  return [
    balance.cmp(0) < 0 && `${peso(balance.neg())} was paid too much. Give it back, or keep it for later charges.`,
    ...off.map((line) => `The deduction ${line.Description} of ${peso(dec(line.LineTotal).abs())} was made from a night that moved, so it was taken off too. Write it again if it still applies.`),
  ].filter(Boolean);
}
