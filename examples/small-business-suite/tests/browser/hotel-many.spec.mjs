// Runs with plain node: node tests/browser/hotel-many.spec.mjs
// A hotel with more customers than a page reads: the oldest is found all the same. And the guest ledger beside the books.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { check, openShift } from './hotel-browser.mjs';
import { serve, WEB } from './server.mjs';

const SAVED = 'await store.batch(steps, { key: `sample-${today()}` });';
const MANY = `for (const account of (await import('../parts/books/chart.mjs')).ACCOUNTS) add('account', { ...account });
    ${SAVED}
    const person = (n, data) => ({ id: '20000000-0000-4000-8000-' + String(n).padStart(12, '0'), type: 'customer', state: 'Active', status: 'Published', version: 1, data,
      createdAt: new Date(Date.UTC(2016, 0, 1) + n * 3600000).toISOString(), updatedAt: new Date(Date.UTC(2016, 0, 1) + n * 3600000).toISOString(), createdBy: null, lastModifiedBy: null });
    await store.adopt({ put: [person(0, { FirstName: 'Nora', LastName: 'Oldest', Phone: '0917 555 0001' }), ...Array.from({ length: 5200 }, (_, i) => person(i + 1, { FirstName: 'Guest', LastName: 'Number ' + i })),
      ...Array.from({ length: 201 }, (_, i) => ({ ...person(9000 + i, { Number: 'OLD-' + i, GuestName: 'Nora Oldest', Customer: person(0).id, Arrival: '2020-01-01', Departure: '2020-01-02' }), type: 'booking', state: 'CheckedOut' }))] });`;
const sample = readFileSync(new URL('./hotel-sample.mjs', import.meta.url), 'utf8');
assert.ok(sample.includes(SAVED), 'The sample is saved in another way now.');
const site = await serve({ roots: [WEB], extra: { '/demo/index.mjs': Buffer.from(sample.replace(SAVED, () => MANY)) } });

await check('many', 'the oldest of 5,201 customers is found, booked, warned about and merged', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  const finder = page.getByPlaceholder('Type a name or phone number');
  await go('#hotel-new');
  await finder.fill('nora old');
  await page.getByRole('option', { name: /Nora Oldest/ }).first().waitFor();
  await keep('found');
  await page.getByRole('option', { name: /Nora Oldest/ }).first().click();
  assert.equal(await finder.inputValue(), 'Nora Oldest');
  await finder.fill('Nora Oldest');
  await page.getByText('Add new guest').first().click();
  await sees('Nora Oldest is already on the list');

  await go('#setup-customers');
  await sees('Only the newest 5000 are here');
  await box('Search').fill('0917 555 0001');
  await sees('Nora Oldest');
  assert.equal(await main.getByText('Only the newest 5000 are here').count(), 0);
  await keep('customer');
  await main.getByText('Nora Oldest').first().click();
  await dialog.getByRole('heading', { name: '201 bookings' }).waitFor();
  await sees('Only the newest 200 are here', dialog);
  await page.keyboard.press('Escape');
  await closed();
  await box('Search').fill('Number');
  await sees('Type more of the name');
  await box('Search').fill('Number 5199');
  await main.getByText('Guest Number 5199').first().click();
  await button(/^Merge/, dialog).click();
  await dialog.getByPlaceholder('Type a name or phone number').fill('Oldest');
  await dialog.getByRole('option', { name: /Nora Oldest/ }).first().click();
  await sees('This cannot be undone', dialog);
  await keep('merge');
  await button('Go back', dialog).click();
  await page.keyboard.press('Escape');
  await closed();

  await go('#hotel-bookings');
  await sees('Only the newest 200 are here');
  assert.equal(await main.locator('tfoot').count(), 0, 'no totals of a part');
  await keep('bookings');
  await main.getByRole('button', { name: /^Show all \d+$/ }).click();
  await sees(/^2\d\d bookings$/);
  await main.locator('tfoot').first().waitFor({ state: 'attached' });
}, { role: 'Owner', site });

await check('ledger-books', 'the guest ledger says whether the books have the same', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  await openShift(hotel);
  await go('#hotel-new');
  await button(/^101/, main).click();
  await page.getByPlaceholder('Type a name or phone number').fill('Rosa Ledger');
  await page.getByText('Add new guest').first().click();
  await button(/^Save/, main).click();
  await page.getByRole('heading', { name: 'Rosa Ledger' }).waitFor();
  await go('#reports-guest-ledger');
  await sees(/Not compared with the books: not everything of .* is posted yet/);
  await keep('not-posted');
  await go('#books-post');
  await button('Post the day', main).click();
  await page.getByText(/is in the books/).first().waitFor();
  await go('#reports-guest-ledger');
  await sees('The books have the same amount for guests at the end of this day.');
  await keep('same');
}, { role: 'Owner', site });
await site.close();
