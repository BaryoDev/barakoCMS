// What a part has to say about a day is told to whoever posts it, on every screen that posts days.
import test from 'node:test';
import assert from 'node:assert/strict';
import { run } from '../web/engine/run.mjs';
import { inTurn } from '../web/parts/shared/turns.mjs';
import { postDays } from '../web/parts/books/screens/post.mjs';
import { Hotel, OWNER, day } from './hotel-helper.mjs';

/** A guest with a second room for the first night that nobody charged. */
async function withFreeNight() {
  const hotel = await Hotel.open({ shift: false });
  await hotel.clerkAtWork();
  const booking = await hotel.book({ nights: 1 });
  await hotel.store.batch(inTurn(hotel.ctx, { bills: [booking], shifts: [] }, [{
    op: 'create', contentType: 'roomNight', id: crypto.randomUUID(),
    data: { Room: hotel.ids['102'], Night: day(0), Booking: booking, Hold: 'Guest', Rate: hotel.ids.rate, RateName: 'Normal', Breakfast: false, MadeOn: hotel.ctx.businessDate },
  }]), { key: crypto.randomUUID() });
  await hotel.nextDay(1);
  hotel.as(OWNER);
  return hotel;
}

/** Posts days as a screen does, and gives the messages the person sees. */
async function posting(hotel) {
  const seen = [];
  const toast = { good: (m) => seen.push(m), info: (m) => seen.push(m) };
  const send = async (command, input, { saved } = {}) => {
    const done = await run(hotel.store, command, input, hotel.ctx);
    const message = saved?.(done);
    if (message) toast.good(message);
    return done;
  };
  return async (days) => { seen.length = 0; await postDays(send, toast, days); return [...seen]; };
}

test('A night that nobody charged is told when its day is posted, and again when nothing is new', async () => {
  const post = await posting(await withFreeNight());
  const [first, ...more] = await post([day(0)]);
  assert.equal(more.length, 0);
  assert.match(first.title, /is in the books/);
  assert.match(first.detail, /Posted from Hotel\. .*room 102.*no charge/);
  const again = await post([day(0)]);
  assert.equal(again.length, 1);
  assert.match(again[0].title, /Nothing new to post/);
  assert.match(again[0].detail, /room 102.*no charge/);
});

test('Several days posted at once tell it as well', async () => {
  const post = await posting(await withFreeNight());
  const seen = await post([day(0), day(1)]);
  assert.equal(seen.length, 1);
  assert.match(seen[0].detail, /room 102.*no charge/);
  const again = await post([day(0), day(1)]);
  assert.equal(again.length, 1);
  assert.match(again[0].title, /Nothing new to post/);
  assert.match(again[0].detail, /room 102.*no charge/);
});
