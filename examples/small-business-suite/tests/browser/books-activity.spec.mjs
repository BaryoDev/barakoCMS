// Reports, Activity in every kind of business. Run: node tests/browser/books-activity.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

const REFUSED = 'What somebody tried and was refused is not kept';

async function lists({ sees, box, main, keep, page, width }, actions) {
  await sees(REFUSED);
  const options = await box('What was done').locator('option').allInnerTexts();
  assert.deepEqual(actions.filter((action) => !options.includes(action)), [], `The list has: ${options.join(', ')}`);
  const over = await main.locator('table').first().evaluate((table) => table.scrollWidth - table.parentElement.clientWidth);
  assert.ok(width < 700 || over <= 1, `The table is ${over} px too wide.`);
  await keep('list');
  for (const action of actions) {
    await box('What was done').selectOption({ label: action });
    await main.locator('table').getByText(action, { exact: true }).first().waitFor();
  }
  await box('What was done').selectOption({ label: 'Anything' });
  await page.waitForFunction(() => document.querySelectorAll('main tbody tr').length > 3);
}

await check('activity-hotel', 'discounts, cancellations and no-shows of the hotel are listed, and a row opens the bill', async (at) => {
  await lists(at, ['Discount given', 'Booking cancelled', 'No show', 'Refund', 'Shift closed over or short']);
  const { box, main, keep, page } = at;
  // The setup of the tax rates has no page of its own, so it must not look like a link.
  await box('What was done').selectOption({ label: 'Tax and discount rates set' });
  // That row is in the whole list too, so the others have to be gone first.
  await main.locator('tbody tr').filter({ hasNotText: 'Tax and discount rates set' }).first().waitFor({ state: 'detached' });
  await main.locator('tbody').getByText('Tax and discount rates set').first().waitFor();
  assert.equal(await main.locator('tbody').getByRole('button').count(), 0, 'a row without a page looks like a link');
  await box('What was done').selectOption({ label: 'Anything' });
  await box('Search').fill('Senior');
  await keep('senior');
  await main.locator('tbody').getByRole('button', { name: /^Open Bill / }).first().click();
  await page.waitForFunction(() => location.hash.startsWith('#hotel-bill'));
}, { business: 'hotel', role: 'Supervisor', start: 'reports-activity' });

await check('activity-shop', 'the shop has the report in its menu, with what happened at the till and in the stock', async (at) => {
  const { page, main, button, width } = at;
  await page.getByRole('navigation').getByText('Reports', { exact: true }).locator('visible=true').first().click();
  if (width < 700) await button('All Reports screens').click();
  await page.getByText('Activity', { exact: true }).locator('visible=true').first().click();
  await main.getByRole('heading', { name: 'Activity', level: 1 }).waitFor();
  await lists(at, ['Discount given at the till', 'Sale voided', 'Goods taken back', 'Stock adjusted', 'Supplier paid']);
}, { business: 'shop', role: 'Supervisor', start: 'setup-customers' });

await check('activity-builder', 'the builder sees the money that was paid out', async (at) => {
  await lists(at, ['Money paid out']);
}, { business: 'construction', role: 'Owner', start: 'reports-activity' });
