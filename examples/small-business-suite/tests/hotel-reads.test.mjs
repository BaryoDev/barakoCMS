// What a booking reads. The server looks up one more entry for every night it lists, so the nights of other rooms must stay unread.
import test from 'node:test';
import assert from 'node:assert/strict';
import { Hotel, OWNER, day } from './hotel-helper.mjs';

const OTHERS = Array.from({ length: 9 }, (_, i) => `R${i + 1}`);

/** Nine rooms that are taken for two weeks, three that are free, and one guest in room 101. */
async function busyHotel() {
  const hotel = (await Hotel.open()).as(OWNER);
  const steps = OTHERS.map((Code) => ({ op: 'create', contentType: 'room', id: (hotel.ids[Code] = crypto.randomUUID()), data: { Code, RoomType: hotel.ids.standard } }));
  await hotel.store.batch(steps, { key: crypto.randomUUID() });
  for (const room of OTHERS) await hotel.book({ rooms: [room], nights: 14, checkInNow: false });
  return { hotel, booking: await hotel.book({ nights: 3 }) };
}

/** The lists of nights that the work asked for, and how many nights came back. */
async function nightsRead(hotel, work) {
  const { store } = hotel;
  const seen = { requests: 0, rows: 0 };
  hotel.store = new Proxy(store, { get(target, name) {
    if (name !== 'list') return typeof target[name] === 'function' ? target[name].bind(target) : target[name];
    return async (type, ...asked) => {
      const found = await target.list(type, ...asked);
      if (type === 'roomNight') { seen.requests += 1; seen.rows += found.length; }
      return found;
    };
  } });
  try { await work(); } finally { hotel.store = store; }
  return seen;
}

test('Booking, making longer, adding a room and moving read the nights of the wanted rooms on the wanted days only', async () => {
  const { hotel, booking } = await busyHotel();
  assert.equal((await hotel.store.list('roomNight', { state: 'Held' })).length, 9 * 14 + 3);
  const { ids } = hotel;
  const found = {
    book: await nightsRead(hotel, () => hotel.book({ rooms: ['201'], nights: 5, checkInNow: false })),
    bookTwo: await nightsRead(hotel, () => hotel.book({ rooms: ['102', '201'], from: 6, nights: 5, checkInNow: false })),
    extend: await nightsRead(hotel, () => hotel.do('extendStay', { booking, departure: day(5) })),
    addRoom: await nightsRead(hotel, () => hotel.do('addRoom', { booking, room: ids.HALL, from: day(1), to: day(2) })),
    move: await nightsRead(hotel, () => hotel.do('moveRoom', { booking, fromRoom: ids['101'], toRoom: ids['102'], from: day(1), keepPrice: true })),
  };
  // A booking asks once for each room and finds nothing. The others also read the nights of their own bill: 3, then 5, then 6.
  assert.deepEqual(found, {
    book: { requests: 1, rows: 0 }, bookTwo: { requests: 2, rows: 0 }, extend: { requests: 2, rows: 3 }, addRoom: { requests: 2, rows: 5 }, move: { requests: 2, rows: 6 },
  });
});

test('A night that is taken is still found, also in the second room', async () => {
  const { hotel } = await busyHotel();
  await assert.rejects(hotel.book({ rooms: ['201', 'R3'], from: 13, nights: 3, checkInNow: false }), /Room R3 is taken on 15 Mar\. Choose another room/);
});
