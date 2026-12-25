// What a business sees that is not registered for VAT today, but was until yesterday: no VAT to claim or to print, and yesterday's VAT as it was.
// Run: node tests/browser/books-not-registered.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

const SAMPLE = sampleWith(`
  const { addDays } = await import('../shell/dates.mjs');
  const setting = (EffectiveFrom, VatRegistered, ReplacedOn) => ({ op: 'create', contentType: 'taxSetting', id: newId(), data: { EffectiveFrom, VatRegistered, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare', ...(ReplacedOn && { ReplacedOn }) } });
  await store.batch([setting('2020-01-01', true, today), setting(today, false)], { key: newId() });
  await store.batch([{ op: 'create', contentType: 'staff', id: newId(), data: { Name: 'Sample Owner', Position: 'Owner', UserId: users[0].id } }], { key: newId() });
  await run(books.setUpChart);
  const { id: project } = await run(commands.createProject, { name: 'Sample house', customer: { LastName: 'Dela Cruz', FirstName: 'Juan' } });
  const quote = await run(commands.createEstimate, { project, items: [{ division: 'Masonry', description: 'Wall', unit: 'sq m', qty: 10, material: 1000 }] });
  await run(commands.sendEstimate, { estimate: quote.id });
  await run(commands.acceptEstimate, { estimate: quote.id, retentionRate: 0.1 });
  await run(books.payVoucher, { date: addDays(today, -1), payee: 'Yesterday store', purpose: 'Paper', account: '6050', amount: 1000, inputVat: 120 });`);
const own = { extra: SAMPLE, business: 'sample' };

await check('books-no-vat', 'VAT to claim is asked only on a day of the registration, and nothing typed is lost', async (at) => {
  const { go, box, button, sees, pick, keep, page, dialog, text } = at;
  await go('#books-voucher');
  await sees(/not registered for VAT on this date/);
  assert.equal(await page.getByLabel(/VAT you can claim/).count(), 0);
  await keep('form');
  await box('Paid to').fill('Corner store');
  await box('What for').fill('Bond paper');
  await pick('Kind of cost', '6050');
  await box('Amount').fill('1000');
  const today = await box('Date').inputValue();
  const yesterday = new Date(Date.parse(`${today}T00:00:00Z`) - 864e5).toISOString().slice(0, 10);
  await box('Date').fill(yesterday);
  await box('VAT you can claim').fill('120');
  await button('Pay PHP 1,120.00').waitFor();
  await box('Date').fill(today);
  await sees('No VAT can be claimed on this date');
  await keep('typed-before');
  await button('Pay PHP 1,120.00').click();
  await sees(/Add it to the cost first/);
  await button('Add it to the cost').click();
  assert.equal((await box('Amount').inputValue()).replaceAll(',', ''), '1120.00');
  await button('Pay PHP 1,120.00').click();
  await sees('Corner store', dialog);
  assert.doesNotMatch(await text(dialog), /VAT/);
  await button('Print', dialog).click();
  await sees('Received by', dialog);
  assert.doesNotMatch(await text(dialog), /VAT/);
  await keep('print');
}, { ...own, start: 'books-vouchers' });

await check('books-no-vat-report', 'the VAT summary says on which days the business was registered', async (at) => {
  const { go, sees, keep, page, main, text, box } = at;
  await go('#reports-vat');
  await main.getByText(/Registered for VAT on some of these days only|There is VAT here/).first().waitFor();
  await keep('part');
  const to = await box('To').inputValue();
  await box('From').fill(to);
  await sees('Not registered for VAT on these days');
  assert.equal(await main.getByText('VAT charged to customers and VAT paid to suppliers.').count(), 0, 'Nothing is said that is not so for this business.');
  assert.doesNotMatch(await text(), /VAT charged to customers PHP/);
  await keep('none');
  await page.getByRole('button', { name: 'Print' }).first().click();
  await sees('Not registered for VAT on these days', page.getByRole('dialog'));
  await keep('print');
}, { ...own, start: 'books-vouchers' });

await check('construction-no-vat', 'costs, billings and their papers show no VAT', async (at) => {
  const { go, box, button, sees, keep, page, dialog, main, text, pick } = at;
  await go('#construction-costs');
  await sees('Posted for');
  await box('What').fill('Portland cement');
  await box('Price of one').fill('1120');
  await pick('Bought from', 'Mabini Hardware');
  await button('Save the supplier').click();
  assert.equal(await page.getByLabel(/shows VAT/).count(), 0);
  await keep('cost-form');
  await button('Post the cost').click();
  await page.getByText('Portland cement posted, PHP 1,120.00').waitFor();
  assert.doesNotMatch(await text(), /VAT/);
  await main.getByText('Portland cement').first().click();
  await sees('Paid or owed', dialog);
  assert.match(await text(dialog), /Cost PHP ?1,120\.00/);
  assert.doesNotMatch(await text(dialog), /VAT/);
  await page.keyboard.press('Escape');

  await go('#construction-bill');
  await main.getByText('Sample house').first().click();
  await box('Percent done, Wall').fill('50');
  await button('Check the amounts').click();
  // The contract is 10 x 1,000.00 = 10,000.00, and half of it is 5,000.00.
  await sees('5,000.00');
  assert.doesNotMatch(await text(), /VAT/);
  await button('Save the billing').click();
  await button('Print the statement').click();
  await sees('Amount to pay', dialog);
  assert.doesNotMatch(await text(dialog), /VAT/);
  await keep('statement');
}, { ...own, start: 'construction-projects' });
