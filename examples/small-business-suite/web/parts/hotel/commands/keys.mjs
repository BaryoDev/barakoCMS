// Who is in which room now. A night says who paid for a room; someone who stays too long is still in it. The store keeps one guest in a room
// at a time, whatever program asks.
import { clockDay, cmp, create, fail, listAll, today, transition } from './common.mjs';

const usesOf = (store, where) => listAll(store, 'roomUse', { where, state: 'In' });
const leave = (ctx, use) => transition(use.id, 'Leave', { LeftOn: today(ctx) });

/** Steps that hand over these rooms: nights are the held nights the guests come for, one for each room. */
export async function enterRooms(store, ctx, { booking, nights }) {
  const found = await Promise.all(nights.map((night) => usesOf(store, { Room: night.Room })));
  const freed = await Promise.all(found.flat().map((use) => (use.Booking === booking ? leave(ctx, use) : mustHaveLeft(store, ctx, use))));
  const uses = nights.map((night) => create('roomUse', ctx.id(), { Room: night.Room, Booking: booking, RoomNight: night.id, EnteredOn: today(ctx) }));
  return { steps: [...freed, ...uses], first: uses[0]?.id };
}

/** Steps that take the rooms of a booking back, or only one of them. */
export const leaveRooms = async (store, ctx, booking, room) => (await usesOf(store, { Booking: booking, ...(room && { Room: room }) })).map((use) => leave(ctx, use));

/** Someone who was to move by now, or whose event is over, has left this one without a word. Anyone else is still there, however late. */
async function mustHaveLeft(store, ctx, use) {
  const [nights, uses, booking, room] = await Promise.all([
    listAll(store, 'roomNight', { where: { Booking: use.Booking }, state: 'Held' }), usesOf(store, { Booking: use.Booking }), store.get(use.Booking), store.get(use.Room),
  ]);
  const day = clockDay(ctx);
  const past = nights.filter((n) => n.Night <= day).sort((a, b) => cmp(b.Night, a.Night));
  const here = past.find((n) => n.Room === use.Room);
  const type = await store.get(room.data.RoomType);
  // The other rooms of the same bill have keys of their own. Only a night in a room nobody took a key for yet shows a move.
  const movedOn = past.some((n) => n.Night > (here?.Night ?? '') && !uses.some((other) => other.Room === n.Room));
  const isOver = type?.data.Use === 'Function' ? here?.Night !== day : movedOn;
  if (booking.state === 'InHouse' && !isOver) fail(`${booking.data.GuestName} is still checked in to room ${room.data.Code}. Check them out first, or choose another room.`, 'rooms');
  return leave(ctx, use);
}
