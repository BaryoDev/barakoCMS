// What the books ask or refuse on a screen: a clerk's large voucher, a voucher of a closed shift, and sales left out of a closed month.
// Run: node tests/browser/books-guards.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

const SAMPLE = sampleWith(`
  const person = (role) => users.find((user) => user.role === role);
  const staff = Object.fromEntries(['Owner', 'Supervisor', 'Cashier'].map((role) => [role, newId()]));
  const make = (contentType, id, data) => ({ op: 'create', contentType, id, data });
  await store.batch(Object.entries(staff).map(([role, id]) => make('staff', id, { Name: 'Sample ' + role, Position: role, UserId: person(role).id })), { key: newId() });
  await run(books.setUpChart);
  const owner = store.user;
  const [shift, At] = [newId(), new Date().toISOString()];
  store.user = person('Cashier');
  await store.batch([make('shift', shift, { Key: shift, Cashier: staff.Cashier, Drawer: 'Till 1', BusinessDate: today, OpenedAt: At, OpeningCash: 500 })], { key: newId() });
  ctx.shift = shift;
  await run(books.payVoucher, { payee: 'Water station', purpose: 'Drinking water', account: '6050', amount: 100 });
  const { inTurn } = await import('../parts/shared/turns.mjs');
  await store.batch(await inTurn({ id: newId }, { shifts: [shift] }, [{ op: 'transition', id: shift, transition: 'Close', data: { Key: shift, ClosedAt: At, CountedCash: 400, ExpectedCash: 400, OverShort: 0, Report: {} } }]), { key: newId() });
  store.user = owner;`);
const own = { extra: SAMPLE, business: 'sample', start: 'books-vouchers' };

await check('books-approval', 'a cashier pays a large amount only after a supervisor agrees, and nothing typed is lost', async (at) => {
  const { go, box, button, sees, pick, keep, dialog, text, main, closed } = at;
  await go('#books-voucher');
  await box('Paid to').fill('Sample Plumbing');
  await box('What for').fill('A burst pipe');
  await pick('Kind of cost', '6050');
  // The sample cashier paid 100.00 today already, so 900.00 is left.
  await box('Amount').fill('900');
  assert.doesNotMatch(await text(), /asked to approve/);
  await box('Amount').fill('900.01');
  await sees('You already paid out PHP 100.00 on this date. Above PHP 1,000.00 in a day, the owner or a supervisor is asked to approve.');
  await box('Amount').fill('1500');
  await sees(/the owner or a supervisor is asked to approve/);
  await keep('large');
  await button(/^Pay PHP/).click();
  await sees('Approved by', dialog);
  await keep('approve');
  await button('Go back', dialog).click();
  await closed();
  await sees(/Nothing was paid/);
  assert.equal(await box('What for').inputValue(), 'A burst pipe');
  await button(/^Pay PHP/, main).click();
  await box('Why?', dialog).fill('Water on the floor');
  await box('Approved by', dialog).selectOption({ label: 'Sample Supervisor' });
  await button('Approve and pay', dialog).click();
  await sees(/Voucher CV-/, dialog);
  assert.match(await text(dialog), /Sample Plumbing/);
  await keep('paid');
}, { ...own, role: 'Cashier' });

await check('books-final', 'a voucher of a closed shift cannot be voided, and the way to correct it is shown', async (at) => {
  const { button, sees, keep, dialog, main, closed } = at;
  await main.getByText('Water station').first().click();
  await sees(/shift of this voucher is closed/, dialog);
  assert.equal(await dialog.getByRole('button', { name: 'Void it' }).count(), 0);
  await keep('final');
  await button('Write the correction', dialog).click();
  await closed();
  await sees('Write a journal entry');
}, own);

await check('books-left-out', 'days left out of a closed month are listed until the month is opened again', async (at) => {
  const { go, box, button, sees, keep, main, because, dialog, page, pick } = at;
  const last = await page.evaluate(() => { const [y, m] = new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Manila' }).format(new Date()).split('-').map(Number); return new Date(Date.UTC(y, m - 1, 0)).toISOString().slice(0, 10); });
  await go('#books-months');
  await sees('Months');
  if (await main.getByRole('button', { name: /^Reopen/ }).first().isVisible() && await main.getByText('No month is waiting to be closed').isVisible()) {
    await button(/^Reopen/).click();
    await because('A late delivery');
    await button('Reopen the month').click();
    await dialog.waitFor({ state: 'detached' });
  }
  await go('#construction-costs');
  await box('Date of the cost').fill(last);
  await box('What').fill('Late cement');
  await box('Quantity').fill('2');
  await box('Price of one').fill('250');
  await pick('Bought from', 'Mabini Hardware');
  await button('Post the cost').click();
  await sees(/Late cement/);
  await go('#books-months');
  await button('Close without them').click();
  await dialog.getByRole('button', { name: /^Close/ }).last().click();
  await dialog.waitFor({ state: 'detached' });
  await sees(/not in the books, and .* is closed/);
  await keep('months');
  await go('#books-post');
  await sees(/in a closed month cannot be posted/);
  assert.equal(await main.getByRole('button', { name: /^Post all/ }).count(), 0);
  await keep('post');
});

await check('books-limit', 'the owner sets how much a clerk may pay out in a day', async (at) => {
  const { go, box, button, sees, keep, page, main } = at;
  await go('#setup-business');
  await box('A clerk may pay out in a day').fill('2500');
  await box('A clerk may pay out in a day').scrollIntoViewIfNeeded();
  await keep('limit');
  await button('Save the details').click();
  await page.getByText('Business details saved').waitFor();
  await go('#books-vouchers');
  await sees('Money paid out');
  await go('#setup-business');
  await main.getByLabel(/^A clerk may pay out/).waitFor();
  assert.match(await box('A clerk may pay out in a day').inputValue(), /^2,?500(\.00)?$/);
});
