// A count with a difference, explained and posted, and goods moved from one place to another and back.
import assert from 'node:assert/strict';
import { check } from './inventory-browser.mjs';

const BLEACH = 'Bleach 500 ml';
const figure = async ({ go, main, page, text }, item) => {
  await go('#inventory-stock');
  await page.getByPlaceholder('Scan, or type a name or code').fill(item);
  await main.getByText(item).first().waitFor();
  return new RegExp(`${item}.*?(-?\\d+) bottle`).exec(await text())?.[1];
};

await check('count', 'a count with a difference is explained, then posted', async (shop) => {
  const { box, button, dialog, go, keep, line, main, page, pick, sees, text } = shop;
  assert.equal(await figure(shop, BLEACH), '19');
  await go('#inventory-count');
  await line('Banana ketchup').waitFor();
  await button('Save the count').click();
  await sees(/An empty shelf is 0/);
  await pick('Go to an item', 'bleach');
  const bleach = box(`Counted: ${BLEACH}`);
  await bleach.waitFor();
  await page.waitForFunction((name) => document.activeElement?.getAttribute('aria-label') === name || document.activeElement?.labels?.[0]?.textContent.includes(name), `Counted: ${BLEACH}`);
  await page.keyboard.type('17');
  await page.keyboard.press('Enter');
  await page.keyboard.type('90');
  await keep('count-typed');

  await page.reload();
  await bleach.waitFor();
  assert.equal(await bleach.inputValue(), '17', 'what was typed is still there after the page is opened again');
  await button('Save the count of 2 items').click();
  await sees('What explains the differences?');
  await sees('-2');
  await keep('count-review');
  await button('Post 1 difference').click();
  await sees('Write what explains the differences.');
  await box('What explains the differences?').fill('Two bottles leaked');
  await button('Post 1 difference').click();
  await sees(/is posted/, page.locator('body'));
  await keep('count-posted');
  assert.equal(await figure(shop, BLEACH), '17');

  await go('#inventory-adjustments');
  await sees('Two bottles leaked').catch(() => {});
  await main.getByText(/^SC-2026-00002/).first().click();
  await sees('Two bottles leaked', dialog);
  assert.match(await text(dialog), shop.phone ? /Before 19 After 17/ : /19 17 -2/);
  await keep('count-in-the-list');
});

await check('move', 'goods move to the stock room and back', async (shop) => {
  const { box, button, go, keep, line, page, pick, sees, text } = shop;
  await go('#inventory-transfer');
  await box('From').waitFor();
  await box('From').selectOption({ label: 'Store' });
  await box('To').selectOption({ label: 'Stock room' });
  await pick('Add an item', 'bleach');
  await box(`Move ${BLEACH}`).fill('25');
  await sees('More than Store has');
  await box(`Move ${BLEACH}`).fill('5');
  assert.match(await text(line(BLEACH)), /5$|5 *(bottle)?$/);
  await keep('move');
  await button('Move to Stock room').click();
  await sees(/1 item moved to Stock room/, page.locator('body'));
  await keep('move-saved');
  assert.equal(await figure(shop, BLEACH), '19');
  assert.match(await text(), shop.phone ? /Stock room 5, Store 14/ : /bottle 5 14/);
  await go('#inventory-transfer');
  await button('Move it back').click();
  await sees(/Moved back to Store/, page.locator('body'));
  await figure(shop, BLEACH);
  await page.waitForTimeout(300);
  assert.match(await text(), shop.phone ? /19 bottle/ : /bottle 0 19/);
});

await check('clerk', 'a stock clerk counts, and a supervisor posts', async ({ box, button, go, main, page, sees, keep }) => {
  await go('#inventory-count');
  await box(`Counted: ${BLEACH}`).fill('0');
  await button('Save the count of 1 item').click();
  await sees('A supervisor or the owner posts this count');
  assert.equal(await main.getByRole('button', { name: /^Post/ }).count(), 0);
  await keep('clerk-count');
  await go('#inventory-reorder');
  await button(/Make 1 order/).click();
  await sees('It waits for approval');
  assert.equal(await main.getByRole('button', { name: /Approve|Receive a delivery/ }).count(), 0);
  await go('#inventory-reorder');
  await sees(/already on order PO-/);
  await sees('Make the orders');
  await keep('clerk-reorder');
  assert.equal(await page.getByText('We owe').count(), 0);
}, { role: 'Stock clerk' });
