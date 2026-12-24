import assert from 'node:assert/strict';
import { test } from 'node:test';
import { readCsv } from '../web/parts/hotel/screens/csv-read.mjs';
import { copyOf } from '../tools/save-copy.mjs';

const packageDocument = {
  contentTypes: {
    room: { displayName: 'Room', fields: [{ name: 'Code', type: 'string' }, { name: 'Notes', type: 'string' }] },
    booking: {
      displayName: 'Booking',
      fields: [{ name: 'GuestName', type: 'string', displayName: 'Guest' }, { name: 'Room', type: 'reference', referenceType: 'room' }, { name: 'Deposit', type: 'money', currency: 'PHP' }],
    },
    turn: { displayName: 'Turn', fields: [{ name: 'Count', type: 'int' }] },
  },
};
const id = () => crypto.randomUUID();

test('Every entry is saved, with voided ones, the names beside the ids, and nothing a spreadsheet would run', async () => {
  const [room, first, second] = [id(), id(), id()];
  const held = {
    room: [{ id: room, data: { Code: '101', Notes: '=1+1, by the "stairs"' } }],
    booking: [
      { id: first, state: 'Open', data: { GuestName: 'Ana Cruz', Room: room, Deposit: 1500.5 } },
      { id: second, state: 'Voided', data: { GuestName: 'Ben Lim', Room: room } },
    ],
    turn: [{ id: id(), data: { Count: 1 } }],
  };

  const files = await copyOf({ list: async (type) => held[type] }, packageDocument);
  assert.deepEqual(Object.keys(files).sort(), ['booking.csv', 'room.csv']);
  const [head, ...rows] = readCsv(files['booking.csv']).filter((cells) => cells.length > 1);
  assert.deepEqual(head, ['Id', 'State', 'Guest', 'Room', 'Room (Id)', 'Deposit']);
  assert.equal(rows.length, 2);
  assert.deepEqual(rows.find((row) => row[0] === first), [first, 'Open', 'Ana Cruz', '101', room, '1500.50']);
  assert.equal(rows.find((row) => row[0] === second)[1], 'Voided');
  assert.match(files['room.csv'], /"'=1\+1, by the ""stairs"""/);
});

test('A list that could not be read whole is refused', async () => {
  const part = Object.assign([{ id: 'a', data: {} }], { total: 2, capped: true });
  await assert.rejects(copyOf({ list: async () => part }, packageDocument), /Only 1 of 2 entries of room/);
});
