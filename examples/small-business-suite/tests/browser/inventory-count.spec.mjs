// A count with a difference, explained and posted, and goods moved from one place to another and back.
import assert from 'node:assert/strict';
import { check, onHand, CORD, orderCordsOnly, runLow } from './inventory-browser.mjs';

const BLEACH = 'Bleach 500 ml';
const bottles = (shop) => onHand(shop, BLEACH, 'bottle');

await check('count', 'a count with a difference is explained, then posted', async (shop) => {
  const { box, button, dialog, go, keep, line, main, page, pick, sees, text } = shop;
  const before = await bottles(shop);
  assert.ok(before > 2);
  const left = String(before - 2);
  const next = await onHand(shop, 'Bottled water 500 ml', 'bottle');
  await go('#inventory-count');
  await line('Banana ketchup').waitFor();
  await button('Save the count').click();
  await sees(/An empty shelf is 0/);
  await pick('Go to an item', 'bleach');
  const bleach = box(`Counted: ${BLEACH}`);
  await bleach.waitFor();
  await page.waitForFunction((name) => document.activeElement?.getAttribute('aria-label') === name || document.activeElement?.labels?.[0]?.textContent.includes(name), `Counted: ${BLEACH}`);
  await page.keyboard.type(left);
  await page.keyboard.press('Enter');
  await page.keyboard.type(String(next));
  await keep('count-typed');

  await page.reload();
  await bleach.waitFor();
  assert.equal(await bleach.inputValue(), left, 'what was typed is still there after the page is opened again');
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
  assert.equal(await bottles(shop), before - 2);

  await go('#inventory-adjustments');
  await main.getByText(/^SC-2026-00002/).first().click();
  await sees('Two bottles leaked', dialog);
  assert.match(await text(dialog), new RegExp(`${before} ${left} -2`));
  await keep('count-in-the-list');
});

await check('move', 'goods move to the stock room and back', async (shop) => {
  const { box, button, go, keep, line, page, pick, sees, text } = shop;
  const before = await bottles(shop);
  assert.ok(before > 5 && before < 25);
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
  assert.equal(await bottles(shop), before);
  assert.match(await text(), new RegExp(shop.phone ? `Stock room 5, Store ${before - 5}` : `bottle 5 ${before - 5}`));
  await button('Move it back').click();
  await sees(/Moved back to Store/, page.locator('body'));
  await bottles(shop);
  await page.waitForTimeout(300);
  assert.match(await text(), new RegExp(shop.phone ? `${before} bottle` : `bottle 0 ${before}`));
});

await check('clerk', 'a stock clerk counts, and a supervisor posts', async (shop) => {
  const { as, box, button, go, main, page, sees, keep } = shop;
  await runLow(shop);
  await as('Stock clerk');
  await go('#inventory-count');
  await box(`Counted: ${BLEACH}`).fill('0');
  await button('Save the count of 1 item').click();
  await sees('A supervisor or the owner posts this count');
  assert.equal(await main.getByRole('button', { name: /^Post/ }).count(), 0);
  await keep('clerk-count');
  await go('#inventory-reorder');
  await orderCordsOnly(shop);
  await button(/Make 1 order/).click();
  await sees('It waits for approval');
  assert.equal(await main.getByRole('button', { name: /Approve|Receive a delivery/ }).count(), 0);
  await go('#inventory-reorder');
  await sees(/already on order PO-/);
  assert.equal(await box(`Order ${CORD}`).isChecked(), false);
  await keep('clerk-reorder');
  assert.equal(await page.getByText('We owe').count(), 0);
});

await check('first-goods', 'the forms say at what cost the first goods of a place are taken in, and how to leave the VAT out', async (shop) => {
  const { box, button, go, keep, main, pick, sees, text } = shop;
  const words = main.getByText('These are taken in at the cost on the item');
  await go('#inventory-count');
  await box(`Counted: ${BLEACH}`).fill('900');
  await main.page().waitForTimeout(500);
  assert.equal(await words.count(), 0, 'more of what has an average cost comes in at that cost');
  await box('Where').selectOption({ label: 'Stock room' });
  await words.waitFor();
  await sees('first write the cost without VAT on the item, then post the count, and then write the old cost back');
  await words.scrollIntoViewIfNeeded();
  await keep('first-count');
  await button('Save the count of 1 item').click();
  await sees('What explains the differences?');
  await words.waitFor();
  const worth = main.getByText('Value of the differences').locator('..');
  const before = await text(worth);
  assert.match(before, /[1-9]\d*\.\d\d/, `goods without an average cost are not worth nothing: ${before}`);
  await keep('first-count-post');
  await box('What explains the differences?').fill('First count of this place');
  await button('Post 1 difference').click();
  await main.getByText('Waits for posting').waitFor({ state: 'detached' });
  assert.equal(await text(worth), before);

  await go('#inventory-adjust');
  await main.getByRole('radio').first().waitFor();
  await main.getByRole('radio', { name: /found/i }).first().check();
  await box('Where').selectOption({ label: 'Stock room' });
  await pick('Add an item', 'ketchup');
  await main.getByLabel(/: Banana ketchup/).first().fill('3');
  await words.waitFor();
  await sees('then correct the stock, and then write the old cost back');
  await words.scrollIntoViewIfNeeded();
  await keep('first-correction');
});
