// Rooms: which are free, what they cost, how they stand, and closing one for repairs.
import {
  addDays, command, create, dayFrom, dayText, dec, eachDay, fail, getOne, isBlank, listAll, listSome, later, nowText, today,
} from './common.mjs';
import { holdNight, releaseNight } from './history.mjs';

export const MOST_NIGHTS = 45;
const NOT_READY = { Dirty: 'is not cleaned yet', Cleaning: 'is still being cleaned', OutOfOrder: 'is out of order' };
const STATES = ['Clean', 'Dirty', 'Cleaning', 'Inspected', 'OutOfOrder'];

export const nightsOf = (arrival, departure) => (departure > arrival ? eachDay(arrival, addDays(departure, -1)) : []);

/** The nights held in these rooms on these days. Each room is asked for by itself: the server looks up one more entry for every night it lists. */
export async function heldOn(store, rooms, days) {
  if (days.length === 0) return [];
  const wanted = new Set(days);
  const ordered = [...wanted].sort();
  const Night = { gte: ordered[0], lte: ordered.at(-1) };
  const found = await Promise.all([...new Set(rooms)].map((Room) => listAll(store, 'roomNight', { where: { Room, Night }, state: 'Held' })));
  return found.flat().filter((night) => wanted.has(night.Night));
}

/** Says which nights are taken. The store's own rule still decides when two people save at once. */
export async function mustBeFree(store, rooms, days, field = 'rooms') {
  const wanted = new Map(rooms.map((room) => [room.id, room]));
  const taken = await heldOn(store, [...wanted.keys()], days);
  if (taken.length === 0) return;
  const text = [...wanted.values()].map((room) => {
    const days_ = taken.filter((n) => n.Room === room.id).map((n) => n.Night).sort();
    return days_.length > 0 && `Room ${room.Code} is taken on ${days_.map(dayText).join(', ')}.`;
  }).filter(Boolean).join(' ');
  fail(`${text} Choose another room or other dates.`, field);
}

export async function getRoom(store, id, field = 'rooms') {
  const room = await getOne(store, 'room', id, 'Choose a room.', field);
  if (room.Inactive) fail(`Room ${room.Code} is not in use.`, field);
  return room;
}

/** How a room stands now. The store lists the newest first. */
export async function roomState(store, roomId) {
  const [newest] = await listSome(store, 'roomState', { where: { Room: roomId }, limit: 1 });
  return newest ?? null;
}

/** How the rooms stand now: { room id: state }. The newest hundred nearly always hold them all; older ones are asked for room by room. */
export async function roomStates(store) {
  const [newest, rooms] = await Promise.all([listSome(store, 'roomState', { limit: 100 }), listAll(store, 'room')]);
  const found = new Map();
  for (const state of newest) if (!found.has(state.Room)) found.set(state.Room, state);
  const missing = newest.capped ? rooms.filter((room) => !found.has(room.id)) : [];
  const older = await Promise.all(missing.map((room) => roomState(store, room.id)));
  older.filter(Boolean).forEach((state) => found.set(state.Room, state));
  return found;
}

export async function mustBeReady(store, rooms) {
  const states = await Promise.all(rooms.map((room) => roomState(store, room.id)));
  rooms.forEach((room, i) => {
    const state = states[i]?.State;
    if (NOT_READY[state]) fail(`Room ${room.Code} ${NOT_READY[state]}. Mark it clean first or choose another room.`, 'rooms');
  });
}

export async function defaultRate(store, room) {
  const rates = (await listAll(store, 'roomRate', { where: { RoomType: room.RoomType } })).filter((r) => !r.Inactive);
  return rates.find((r) => r.DefaultFor) ?? rates[0] ?? fail(`Room ${room.Code} has no price yet. Add one in Settings first.`, 'rooms');
}

export async function rateFor(store, room, rateId) {
  if (!rateId) return defaultRate(store, room);
  const rate = await getOne(store, 'roomRate', rateId, 'Choose a price for the room.', 'rooms');
  if (rate.Inactive) fail(`The price ${rate.Name} is not used any more. Choose another one.`, 'rooms');
  if (rate.RoomType !== room.RoomType) fail(`The price ${rate.Name} is for another type of room than ${room.Code}.`, 'rooms');
  return rate;
}

/** The price a night was sold at. After a move at the old price it belongs to another type of room, which is right. */
export const rateOfNight = (store, night) => getOne(store, 'roomRate', night.Rate, 'The price of this night was not found. Choose one again.', 'nights');

export function priceOn(rate, breakfast) {
  if (!breakfast) return dec(rate.RoomOnly);
  return isBlank(rate.WithBreakfast) ? fail(`The price ${rate.Name} has no breakfast in it.`, 'rooms') : dec(rate.WithBreakfast);
}

export const staffOf = async (store, ctx) => {
  const staff = await listAll(store, 'staff');
  return staff.find((s) => s.id === ctx.user?.staff || s.id === ctx.user?.id || (ctx.user?.id && s.UserId === ctx.user.id))
    ?? staff.find((s) => ctx.user?.name && s.Name === ctx.user.name) ?? null;
};

export const markRoom = (ctx, room, state, extra = {}) => create('roomState', ctx.id(), { Room: room, State: state, At: nowText(ctx), ...extra });

export async function setRoomState(store, input, ctx) {
  const room = await getRoom(store, input.room, 'room');
  if (!STATES.includes(input.state)) fail('Choose how the room is.', 'state');
  const staff = await staffOf(store, ctx);
  const step = markRoom(ctx, room.id, input.state, { Staff: staff?.id, Note: input.note });
  return command(ctx, [step], { id: step.id, room: room.id, state: input.state });
}

/** Closes a room for repairs. `to` is the day it is open again, as with a stay. */
export async function blockRoom(store, input, ctx) {
  const room = await getRoom(store, input.room, 'room');
  const from = dayFrom(input.from, 'from', 'first');
  const to = dayFrom(input.to, 'to', 'last');
  if (from < today(ctx)) fail('A day that is over cannot be closed any more.', 'from');
  const days = nightsOf(from, to);
  if (days.length === 0) fail('The day it opens again must be after the first day.', 'to');
  if (days.length > 90) fail('Close a room for at most 90 days at a time.', 'to');
  await mustBeFree(store, [room], days, 'from');
  const steps = days.map((Night) => holdNight(ctx, ctx.id(), { Room: room.id, Night, Hold: 'Maintenance', Note: input.note }));
  return command(ctx, steps, { id: steps[0].id, room: room.id, nights: days.length });
}

export async function unblockRoom(store, input, ctx) {
  const room = await getOne(store, 'room', input.room, 'Choose a room.', 'room');
  const from = later(dayFrom(input.from, 'from', 'first'), today(ctx));
  const held = await listAll(store, 'roomNight', { where: { Room: room.id, Hold: 'Maintenance', Night: { gte: from } }, state: 'Held' });
  const nights = held.filter((n) => isBlank(input.to) || n.Night < input.to);
  if (nights.length === 0) fail(`Room ${room.Code} is not closed on those days.`, 'from');
  return command(ctx, nights.map((n) => releaseNight(ctx, n)), { id: room.id, room: room.id, nights: nights.length });
}
