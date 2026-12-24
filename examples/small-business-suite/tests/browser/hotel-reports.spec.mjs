// Runs with plain node: node tests/browser/hotel-reports.spec.mjs
// Every hotel report on the practice hotel: it opens, holds rows, prints and saves as a spreadsheet. Then customers, and the papers of a bill.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { check } from './hotel-browser.mjs';

const REPORTS = [
  ['hotel-day', 'Hotel day', 'hotel-day'], ['shifts', 'Shifts', 'shift-list'], ['room-revenue', 'Room revenue', 'room-revenue'], ['sales-kind', 'Sales by kind', 'sales-by-kind'],
  ['booking-sales', 'Sales by booking', 'booking-sales'], ['guest-ledger', 'Guest ledger', 'guest-ledger'], ['discounts', 'Discount register', 'discount-register'], ['voids', 'Voids', 'void-register'],
  ['agents', 'Agent commission', 'agent-commission'], ['sources', 'Where bookings come from', 'booking-sources'], ['activity', 'Activity', 'activity-log'], ['guests', 'Guests of the day', 'guests-of-the-day'],
];
/** The paper itself. Nothing on it may stick out, because a printer would cut it off. */
async function paper(page, name) {
  const sheet = page.locator(`[data-print="${name}"]`).first();
  await sheet.waitFor();
  const over = await sheet.evaluate((el) => { const edge = el.getBoundingClientRect().right - 8; return Math.max(...[...el.querySelectorAll('td, th')].map((cell) => cell.getBoundingClientRect().right)) - edge; });
  assert.ok(over <= 1, `The paper ${name} is ${Math.round(over)} px too narrow for what is on it`);
  return sheet;
}

await check('reports', 'every report opens, prints and saves', async (hotel) => {
  const { page, main, dialog, keep, button, go } = hotel;
  for (const [id, title, print] of REPORTS) {
    await go(`#reports-${id}`);
    await page.getByRole('heading', { name: title, level: 1 }).waitFor();
    await main.locator('table tbody tr, .cards > *').first().waitFor();
    await keep(id);
    await button(/^Print/, main).click();
    if (id === 'hotel-day') await button('Full page', dialog).click();
    await paper(page, print);
    await dialog.getByText('Not an official receipt').first().waitFor();
    await dialog.getByText(/Printed by/).first().waitFor();
    await keep(`${id}-print`);
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'detached' });
  }
  await go('#reports-booking-sales');
  await page.getByRole('heading', { name: 'Sales by booking' }).waitFor();
  const saving = page.waitForEvent('download');
  await button('Save as spreadsheet', main).click();
  const csv = await readFile(await (await saving).path(), 'utf8');
  assert.ok(csv.trim().split('\n').length > 5, `The spreadsheet should hold the bookings. It holds: ${csv}`);
  assert.match(csv, /BK-2026-/);
}, { role: 'Owner', demo: true });

await check('shifts', 'several shifts added up', async (hotel) => {
  const { page, main, dialog, keep, button, go, sees, text } = hotel;
  await go('#reports-shifts');
  await main.getByRole('checkbox').nth(1).check();
  await main.getByRole('checkbox').nth(2).check();
  await main.getByRole('checkbox').nth(3).check();
  await sees('3 shifts added up');
  await keep('ticked');
  await button('Print the summary').click();
  await paper(page, 'shift-summary');
  assert.equal(await (await paper(page, 'shift-summary')).getByText(/^SH-/).count(), 3, 'Only the ticked shifts belong on the paper.');
  await keep('summary');
  await page.keyboard.press('Escape');
  await main.getByRole('button', { name: /SH-/ }).nth(1).click();
  await sees('Cash in the drawer');
  await button('Print the shift report').click();
  await button('Small roll', dialog).click();
  await paper(page, 'shift-report');
  await keep('roll');
  assert.match(await text(dialog), /Cash that should be in the drawer/);
}, { role: 'Owner', demo: true });

await check('bookings', 'finding an old booking, and its papers', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees } = hotel;
  await go('#hotel-bookings');
  await sees(/^\d+ bookings$/);
  await keep('all');
  await box('Search').fill('no such guest');
  await sees('No booking matches');
  await button('Clear the search').click();
  await box('Status').selectOption({ label: 'Checked out' });
  await sees(/^\d+ bookings$/);
  await button(/^Print/, main).click();
  await paper(page, 'bookings-list');
  await keep('print');
  await page.keyboard.press('Escape');
  await main.getByRole('button', { name: /^Open the bill of/ }).first().click();
  await button(/^Print bill/).click();
  await button('Registration card', dialog).click();
  await paper(page, 'registration-card');
  await keep('card');
  await page.keyboard.press('Escape');
  await go('#hotel-bookings');
  await box('Room').selectOption({ label: 'Garden Hall' }).catch(async () => { const names = await box('Room').locator('option').allInnerTexts(); await box('Room').selectOption({ label: names.find((n) => /hall|function/i.test(n)) }); });
  await sees(/^\d+ bookings?$/);
  await main.getByRole('button', { name: /^Open the bill of/ }).first().click();
  await button(/^Print bill/).click();
  await button('Event contract', dialog).click();
  await paper(page, 'event-contract');
  await keep('contract');
}, { role: 'Front desk', demo: true });

await check('customers', 'one customer, the statement, and two entries merged', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  await go('#setup-customers');
  await button('Add customer').waitFor();
  await keep('list');
  for (const [first, phone] of [['Nena', '0917 555 0777'], ['Nena', '0918 555 0888']]) {
    await button('Add customer').click();
    await box('First name', dialog).fill(first);
    await box('Last name', dialog).fill('Villaluz');
    await box('Phone', dialog).fill(phone);
    if (phone.startsWith('0918')) { await sees('Nena Villaluz is already on the list', dialog); await keep('same-name'); }
    await button('Save', dialog).click();
    await closed();
  }
  await box('Search').fill('Villaluz');
  await main.getByRole('button', { name: /Nena Villaluz/ }).first().click();
  await sees('No bookings', dialog);
  await button('Statement of account', dialog).click();
  await sees('Nothing on account on these days', dialog);
  await keep('statement');
  await button('Print the statement', dialog).click();
  await paper(page, 'statement');
  await keep('statement-print');
  await page.keyboard.press('Escape');
  await button('Close', dialog).click();
  await button('Merge with another entry', dialog).click();
  await dialog.getByPlaceholder('Type a name or phone number').fill('Villaluz');
  await page.getByRole('option', { name: /Villaluz/ }).first().click();
  await dialog.getByRole('radio').nth(1).check();
  await keep('merge');
  await button('Merge the two', dialog).click();
  await closed();
  const entries = main.getByRole('button', { name: /^Open Nena Villaluz/ });
  await entries.nth(1).waitFor({ state: 'detached' });
  assert.equal(await entries.count(), 1, 'One entry is left.');
  await keep('merged');
}, { role: 'Owner', demo: true });
