// Who owes what, found by either name, and the same in Setup, at the till and in the books. Run: node tests/browser/books-owed-everywhere.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

/** No column is out of sight on a desk screen. */
async function inSight({ main, width }) {
  const over = await main.locator('table').first().evaluate((table) => table.scrollWidth - table.parentElement.clientWidth);
  assert.ok(width < 700 || over <= 1, `The table is ${over} px too wide.`);
}

/** The amount in the row of a customer, under a heading. On a phone each row is a card with the heading beside the amount. */
async function amountOf({ main }, name, title) {
  const row = main.locator('tbody tr').filter({ hasText: name }).first();
  await row.waitFor();
  const found = await row.evaluate((tr, heading) => {
    const headings = [...tr.closest('table').querySelectorAll('thead th')].map((th) => th.innerText.trim());
    return tr.children[headings.findIndex((text) => text.startsWith(heading))]?.textContent ?? '';
  }, title);
  return /[\d,]+\.\d\d/.exec(found)?.[0] ?? found;
}

await check('owed-names', 'a guest of a company is found by the company and by their own name', async (at) => {
  const { go, button, box, sees, keep, dialog, main, closed } = at;
  await button('Add customer').click();
  await box('First name', dialog).fill('Ana');
  await box('Last name', dialog).fill('Lim');
  await box('Company', dialog).fill('Lim Trading');
  await box('Credit limit', dialog).fill('5000');
  await button('Save', dialog).click();
  await closed();
  await go('#books-receivables');
  await main.getByRole('heading', { name: 'Owed by customers', level: 1 }).waitFor();
  await box('Search').fill('ana lim');
  await sees('Choose Every customer to look for them there');
  await keep('not-among-those-who-owe');
  await main.getByRole('radio', { name: 'Every customer' }).check();
  for (const text of ['ana', 'lim trading']) {
    await box('Search').fill(text);
    await main.getByRole('button', { name: /Lim Trading, Ana Lim/ }).first().waitFor();
  }
  await keep('found');
  await sees('5,000.00 left');
}, { business: 'hotel', role: 'Owner', start: 'setup-customers' });

await check('owed-same', 'a customer of the shop owes the same in Setup, at the till and in the books', async (at) => {
  const { go, button, box, sees, keep, dialog, main, text } = at;
  assert.ok(!(await text()).includes('stayed'), 'Nobody stays in a shop.');
  await sees('Everybody who bought something or has an account.');
  await box('Search').fill('Marites Carinderia');
  await main.locator('tbody tr').nth(1).waitFor({ state: 'detached' });
  const owed = await amountOf(at, 'Marites', 'Owes');
  assert.match(owed, /^[1-9]/);
  assert.equal(await amountOf(at, 'Marites', 'Credit limit'), '5,000.00');
  await keep('setup');
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await sees(owed, dialog);
  assert.equal(await dialog.getByText('Bookings').count(), 0);
  await keep('customer');
  await button('Statement of account', dialog).click();
  await sees('Goods, charged to account', dialog);
  await sees(owed, dialog);
  await keep('statement');
  await button('Close', dialog).click();
  await go('#pos-accounts');
  await main.getByRole('heading', { name: 'Customer accounts', level: 1 }).waitFor();
  assert.equal(await amountOf(at, 'Marites', 'Owed'), owed);
  await sees(/^[\d,.]+ left$/);
  await inSight(at);
  await keep('till');
  await go('#books-receivables');
  await main.getByRole('heading', { name: 'Owed by customers', level: 1 }).waitFor();
  assert.equal(await amountOf(at, 'Marites', 'Owed'), owed);
  await sees(/^[\d,.]+ left$/);
  await inSight(at);
  await keep('books');
}, { business: 'shop', role: 'Supervisor', start: 'setup-customers' });
