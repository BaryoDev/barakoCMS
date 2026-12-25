// What a discount covers and how large it is. A towel costs 75.00 and is marked as having no senior or PWD discount.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Hotel, refused, senior } from './hotel-helper.mjs';

const standing = async (hotel, booking) => (await hotel.bill(booking)).lines.filter((l) => !l.isReversal && !l.isReversed);
const totals = async (hotel, booking) => Object.fromEntries((await standing(hotel, booking)).map((l) => [l.Kind, l.LineTotal]));

test('An item marked as having no senior discount gets none, ticked alone or with every charge', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.do('addCharge', { booking, item: hotel.ids.towel });
  await hotel.do('addCharge', { booking, kind: 'Function', description: 'Garden corner', unitPrice: 500, reason: 'Small party' });
  const lines = await standing(hotel, booking);
  assert.equal(lines.length, 3);
  const towel = lines.find((l) => l.Kind === 'Item').id;
  await refused(hotel.do('applyDiscount', { booking, discount: senior(), lines: [towel], reason: 'Card shown' }), /Extra towel: no senior discount: the item is marked that way in Setup/);
  await refused(hotel.do('correctCharge', { booking, line: towel, change: { discount: senior() }, reason: 'Card shown' }), /no senior discount/);
  const given = await hotel.do('applyDiscount', { booking, discount: senior(), lines: lines.map((l) => l.id), reason: 'Card shown' });
  assert.deepEqual(given.none.map((one) => [one.description, one.why]).sort(), [['Extra towel', 'no senior discount: the item is marked that way in Setup'], ['Garden corner', 'no senior discount: agreed as one price for a group']]);
  assert.deepEqual(await totals(hotel, booking), { Room: 800, Item: 75, Function: 500 });
});

test('A discount agreed by hand covers what is ticked, the towel as well', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.do('addCharge', { booking, item: hotel.ids.towel });
  const lines = (await standing(hotel, booking)).map((l) => l.id);
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Manual', percentOff: 10 }, lines, reason: 'Regular guest' });
  assert.deepEqual(await totals(hotel, booking), { Room: 1008, Item: 67.5 });
});

test('A percent and an amount are one discount: the percent first, then the amount from what is left', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book({ from: 2, nights: 2 });
  await hotel.clerkAtWork();
  const input = { booking, discount: { kind: 'Manual', percentOff: 10, amountOff: 100 }, lines: (await standing(hotel, booking)).map((l) => l.id), reason: 'Regular guest' };
  await refused(hotel.do('applyDiscount', input), /owner or a supervisor/i);
  const given = await hotel.do('applyDiscount', { ...input, approvedBy: hotel.ids.Supervisor });
  // 1,120.00 less 112.00 is 1,008.00, less 100.00 is 908.00, two nights
  assert.deepEqual([given.change, (await hotel.totals(booking)).charges], [-424, 1816]);
  const note = await hotel.lastNote();
  assert.equal(note.action, 'Discount agreed');
  assert.match(note.detail, /10 percent, then PHP 100\.00 a charge off/);
  assert.match(note.reason, /^10 percent, then PHP 100\.00 a charge: Regular guest$/);
  const [agreed] = await hotel.store.list('approval');
  assert.deepEqual([agreed.data.Amount, agreed.data.ApprovedBy], [424, hotel.ids.Supervisor], 'approved for all that is taken off');
});

test('An amount larger than what the percent leaves takes the charge to zero and not below', async () => {
  const hotel = await Hotel.open();
  const booking = await hotel.book();
  await hotel.do('applyDiscount', { booking, discount: { kind: 'Manual', percentOff: 50, amountOff: 700 }, reason: 'Our mistake' });
  assert.equal((await hotel.totals(booking)).charges, 0);
});
