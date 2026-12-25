// What customers owe: the list, one account, and a payment, on the hotel, the shop and the contractor. Run: node tests/browser/books-receivables.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

/** No column is out of sight on a desk screen. */
async function allInSight({ main, width }) {
  const cut = await main.locator('table').evaluateAll((tables) => tables.filter((table) => table.scrollWidth > table.parentElement.clientWidth + 1).length);
  assert.ok(width < 700 || cut === 0);
}

const number = (text) => Number(text.replaceAll(',', ''));

/** Opens the first account that owes, pays a part of it, and looks at what is left and at the papers. */
const steps = ({ method, drawer }) => async (at) => {
  const { go, button, box, sees, keep, page, dialog, main, closed, figure, text } = at;
  await go('#books-receivables');
  await sees('Owed to the business');
  const all = number(await figure('Owed to the business'));
  assert.ok(all > 0);
  await allInSight(at);
  await keep('list');
  await button('Print', main).click();
  await sees('Owed at the end of', dialog);
  await keep('list-print');
  await button('Close', dialog).click();
  await closed();
  await main.getByRole('radio', { name: 'Late only' }).check();
  await main.getByRole('radio', { name: 'Those who owe' }).check();
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await sees('Not paid yet');
  const owed = number(await figure('Owed now'));
  assert.ok(owed > 100);
  await allInSight(at);
  await keep('account');
  if (drawer) await button(drawer).click();
  await button('Receive a payment').click();
  await box('Amount to pay').fill('0');
  await button(/^Save the payment/, dialog).click();
  await sees(/must be|above|at least/i, dialog);
  await box('Amount to pay').fill(String(owed + 1));
  await button(/^Save the payment/, dialog).click();
  await sees(/is owed on what you chose/, dialog);
  await box('Amount to pay').fill('100');
  await dialog.getByRole('radio', { name: method, exact: true }).check();
  if (method === 'Cash') { await box('Cash received').fill('500'); await sees(/Change PHP 400\.00/, dialog); }
  if (method === 'Cheque') await box('Cheque number').fill('100200');
  await keep('payment');
  await button('Save the payment of PHP 100.00').click();
  await closed();
  await page.getByText(/PHP 100\.00 received from/).first().waitFor();
  await page.waitForFunction((want) => document.querySelector('main').innerText.replaceAll(',', '').includes(want), (owed - 100).toFixed(2));
  assert.match(await text(), method === 'Cheque' ? /Payment/ : /Received on account/);
  await button('Print the statement').click();
  await sees('Statement of account', dialog);
  await sees('Amount owed on', dialog);
  await keep('statement-print');
  await button('Close', dialog).click();
  await closed();
  await go('#books-receivables');
  await sees('Owed to the business');
  await page.waitForFunction((want) => document.querySelector('main').innerText.replaceAll(',', '').includes(want), (all - 100).toFixed(2));
};

await check('receivables-projects', 'what clients of projects owe', steps({ method: 'Cheque' }), { business: 'construction', role: 'Bookkeeper', start: 'books-receivables' });
await check('receivables-shop', 'what customers of the till owe', steps({ method: 'Cash', drawer: 'Store, Joy Salcedo' }), { business: 'shop', role: 'Supervisor', start: 'books-receivables' });
await check('receivables-hotel', 'what hotel guests owe', steps({ method: 'Cash' }), { business: 'hotel', role: 'Front desk', start: 'books-receivables' });
