import { addDays } from '../../../shell/kit.mjs';
import { flat, dayText, stayText, NO_NUMBER } from './common.mjs';

const biggest = (days) => days.reduce((a, b) => (a > b ? a : b), '');

/** Bookings that can still change, as choices for a search box. A booking keeps the dates it was made with, so the true ones come from the nights held. */
export async function openBookings(store, day) {
  const [inside, reserved, held, rooms, types] = await Promise.all([
    store.list('booking', { state: 'InHouse' }), store.list('booking', { state: 'Reserved' }), store.list('roomNight', { where: { Night: { gte: addDays(day, -1) } }, state: 'Held' }), store.list('room'), store.list('roomType'),
  ]);
  const halls = new Set(types.filter((t) => t.data.Use === 'Function').map((t) => t.id));
  const isHall = new Map(rooms.map((r) => [r.id, halls.has(r.data.RoomType)]));
  const nightsOf = new Map();
  for (const night of held.map(flat)) nightsOf.set(night.Booking, [...(nightsOf.get(night.Booking) ?? []), night]);
  return [...inside, ...reserved].map(flat).map((b) => {
    const nights = nightsOf.get(b.id) ?? [];
    const slept = nights.filter((n) => !isHall.get(n.Room));
    const leaves = nights.length === 0 ? b.Departure : biggest([addDays(biggest((slept.length ? slept : nights).map((n) => n.Night)), 1), ...nights.map((n) => n.Night)]);
    const first = nights.map((n) => n.Night).sort()[0] ?? b.Arrival;
    const stay = b.state === 'InHouse' ? `in house until ${dayText(leaves)}` : stayText(first, leaves);
    const event = nights.find((n) => n.EventName)?.EventName ?? b.EventName;
    return { id: b.id, title: b.GuestName || b.Number, code: b.Number, Number: b.Number, sub: [b.Number || NO_NUMBER, stay, event].filter(Boolean).join(', ') };
  });
}
