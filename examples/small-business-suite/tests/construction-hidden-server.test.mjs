// A request may ask to keep an entry hidden. On a server the people who read that type still see it, so that nothing counts that nobody sees.
//   SUITE_SERVER=http://127.0.0.1:5005 SUITE_PASSWORDS=<file of tools/setup-business.mjs> node --test tests/construction-hidden-server.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import * as reports from '../web/parts/construction/reports.mjs';
import { dated, isLive, make, manilaToday, openBusiness } from './access-helper.mjs';
import { driver } from './books-helper.mjs';
import { signedProject } from './construction-helper.mjs';

const skip = !isLive && 'needs SUITE_SERVER and SUITE_PASSWORDS';

test('A cost and a client that were sent as hidden are seen by the site engineer and the owner, and the cost counts', { skip }, async () => {
  const at = await openBusiness();
  const today = manilaToday();
  const owner = await at.storeOf('Owner');
  const { project } = await signedProject(driver(owner, { date: today, user: owner.user }));
  const cost = make('projectCost', { Project: project, Kind: 'Other', ...dated(today), Description: 'Hidden', Qty: 1, Unit: 'lot', Rate: 450, VatRate: 0, PriceIncludesVat: true, PaidFrom: 'Payable' });
  const client = make('customer', { LastName: 'Sample', BirthDate: '1990-01-01', IdNumber: 'X-1' });
  await at.allowed('Owner', { ...cost, sensitivity: 'Hidden' }, { ...client, sensitivity: 'Hidden' });
  for (const role of ['Site engineer', 'Owner']) {
    const store = await at.storeOf(role);
    const { rows, totals } = await reports.costLedger(store, { project });
    assert.deepEqual([rows.map((row) => row.id), totals.paid], [[cost.id], 450], role);
    const seen = (await store.list('customer')).find((entry) => entry.id === client.id);
    assert.equal(seen?.data.LastName, 'Sample', role);
  }
});

test('The site engineer still gets neither the birth date nor the ID of a client, nor a type the role may not read', { skip }, async () => {
  const at = await openBusiness();
  const client = make('customer', { LastName: 'Closed', BirthDate: '1990-01-01', IdNumber: 'X-2' });
  await at.allowed('Owner', client);
  const [owner, engineer] = [await at.storeOf('Owner'), await at.storeOf('Site engineer')];
  assert.equal((await owner.get(client.id)).data.IdNumber, 'X-2');
  const { data } = await engineer.get(client.id);
  assert.equal(data.LastName, 'Closed');
  assert.deepEqual([data.BirthDate, data.IdNumber], [undefined, undefined]);
  assert.ok(!JSON.stringify(await engineer.list('customer')).includes('X-2'));
  for (const type of ['journal', 'shift']) {
    const rows = await engineer.list(type).catch((error) => { assert.equal(error.status, 403); return []; });
    assert.equal(rows.length, 0, type);
  }
});
