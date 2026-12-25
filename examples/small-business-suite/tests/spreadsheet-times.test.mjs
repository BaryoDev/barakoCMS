import test from 'node:test';
import assert from 'node:assert/strict';
import { toCsv } from '../web/shell/csv.mjs';
import { stampOf } from '../web/shell/dates.mjs';

test('A spreadsheet has the time of the shop, on the day it was there', () => {
  // Manila is eight hours ahead of world time: 10:00 is 6 in the evening, and 23:30 is half past seven the next morning.
  const rows = [{ at: '2026-12-25T10:00:00Z', day: '2026-12-25' }, { at: '2026-12-24T23:30:00.000Z', day: '2026-12-25' }, { at: null, day: '' }, { at: 'Not sent yet', day: null }];
  const columns = [{ key: 'at', title: 'Time', type: 'datetime' }, { key: 'day', title: 'Day', type: 'date' }];
  assert.equal(toCsv(columns, rows), 'Time,Day\r\n2026-12-25 18:00,2026-12-25\r\n2026-12-25 07:30,2026-12-25\r\n,\r\nNot sent yet,\r\n');
  assert.equal(stampOf('2026-12-31T16:00:00Z'), '2027-01-01 00:00');
});
