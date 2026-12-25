// Runs with plain node: node tests/browser/menu-fresh.spec.mjs
// A menu link opens a screen fresh. Back, and the way from an entry to its list, keep the filter and the place. A report says when it took over the days of another.
import assert from 'node:assert/strict';
import { check as hotelCheck } from './hotel-browser.mjs';
import { CORD, check as stockCheck } from './inventory-browser.mjs';

/** Opens a screen by the menu, as a person does: the rail at a desk, the list of screens on a phone. */
async function menu(page, route) {
  const link = page.locator(`.rail .screens a[href="#${route}"]`);
  if (await link.isVisible()) { await link.click(); return; }
  const more = page.locator('.rail button.more');
  if (await more.isVisible()) await more.click();
  else {
    const part = page.locator(`.rail .parts > ul > li > a[href^="#${route.split('-')[0]}-"]`);
    if (await part.getAttribute('aria-current') !== 'true') await part.click();
    if (await link.isVisible()) { await link.click(); return; }
    await page.locator('.chooser button').click();
  }
  await page.getByRole('dialog').locator(`a[href="#${route}"]`).click();
}

await hotelCheck('menu-rooms', 'a room picked on the calendar is not in the next new booking', async ({ page, main, dialog, button, sees, keep }) => {
  const pick = async () => {
    await menu(page, 'hotel-calendar');
    const cell = page.locator('[data-cell="0-2"]');
    await cell.focus();
    await page.keyboard.press('Enter');
    await button('New booking', dialog).click();
    await main.getByText(/^Room 101, 1 night/).waitFor();
  };
  await pick();
  await menu(page, 'hotel-new');
  await main.getByText('No room chosen yet').waitFor();
  await keep('same-screen');

  await pick();
  await menu(page, 'hotel-desk');
  await sees('Still to arrive');
  await menu(page, 'hotel-new');
  await main.getByText('No room chosen yet').waitFor();
  await keep('later');

  await pick();
  await page.goBack();
  await page.locator('[data-cell="0-2"]').waitFor();
  await page.goForward();
  await main.getByText('No room chosen yet').waitFor();
  assert.equal(await page.getByRole('button', { name: /^10/, pressed: true }).count(), 0);
});

await stockCheck('menu-stock', 'an item or a delivery without an order is not in the next one from the menu', async ({ page, main, button, sees, line, keep }) => {
  await main.getByRole('button', { name: `Open the stock card of ${CORD}` }).click();
  await button('Correct the stock', main).click();
  await line(CORD).waitFor();
  await menu(page, 'inventory-stock');
  await sees('Extension cord');
  await menu(page, 'inventory-adjust');
  await sees('For goods that broke');
  await page.getByRole('combobox', { name: 'Add an item' }).first().waitFor();
  assert.equal(await line(CORD).count(), 0, 'The item of the last visit is not on the form.');
  await keep('correct');

  await menu(page, 'inventory-receive');
  await sees('Which order did it come from?');
  await button('Receive without an order', main).click();
  await sees('Choose the supplier, then add what came');
  await menu(page, 'inventory-receive');
  await sees('Which order did it come from?');
  await menu(page, 'inventory-stock');
  await sees('Extension cord');
  await menu(page, 'inventory-receive');
  await sees('Which order did it come from?');
  await keep('receive');
});

await stockCheck('menu-list', 'Back and the way to the list keep the filter and the place, the menu does not', async ({ page, main, button, sees, keep }) => {
  const search = page.getByPlaceholder('Scan, or type a name or code');
  const at = () => page.evaluate(() => scrollY);
  const cards = () => main.getByRole('button', { name: /^Open the stock card of/ });
  const isAt = (y) => page.waitForFunction((want) => Math.abs(scrollY - want) < 3, y);

  await cards().first().waitFor();
  assert.ok(await cards().count() > 10, 'the list is long enough to have a place in it');
  await cards().last().scrollIntoViewIfNeeded();
  const place = await at();
  assert.ok(place > 100, `the page is down at ${place}`);
  const last = await cards().last().getAttribute('aria-label');
  await cards().last().click();
  await sees('Last deliveries');
  assert.equal(await at(), 0, 'a card starts at the top');
  await page.goBack();
  await cards().first().waitFor();
  await isAt(place);
  assert.equal(await cards().last().getAttribute('aria-label'), last);
  await keep('place');

  await page.evaluate(() => scrollTo(0, 0));
  await search.fill('extension');
  await cards().nth(1).waitFor({ state: 'detached' });
  await cards().first().click();
  await sees('Last deliveries');
  await main.getByRole('button', { name: 'All stock', exact: true }).click();
  await cards().first().waitFor();
  assert.equal(await search.inputValue(), 'extension', 'by the button of the card');
  await cards().first().click();
  await sees('Last deliveries');
  await page.goBack();
  await cards().first().waitFor();
  assert.equal(await search.inputValue(), 'extension', 'by Back');
  await keep('filter');

  await menu(page, 'inventory-stock');
  await cards().nth(1).waitFor();
  assert.equal(await search.inputValue(), '', 'by the menu, on the list itself');
  await search.fill('extension');
  await cards().first().click();
  await sees('Last deliveries');
  await menu(page, 'inventory-stock');
  await cards().nth(1).waitFor();
  assert.equal(await search.inputValue(), '', 'by the menu, from the card');
});

await stockCheck('menu-days', 'the next report starts with the days chosen last, says so and leads back', async ({ page, main, button, sees, keep }) => {
  const from = main.getByLabel('From', { exact: true }).first();
  const said = main.getByText('These are the days you chose on another report');
  await menu(page, 'reports-stock-movement');
  await from.waitFor();
  const usual = await from.inputValue();
  assert.equal(await said.count(), 0);
  await from.fill('2026-01-05');
  await from.blur();
  await menu(page, 'reports-purchases');
  await said.waitFor();
  assert.equal(await from.inputValue(), '2026-01-05');
  await keep('taken-over');
  await button('Show this month', main).click();
  await said.waitFor({ state: 'detached' });
  assert.equal(await from.inputValue(), usual);
  await menu(page, 'reports-stock-movement');
  await sees('Movement of the stock');
  assert.equal(await from.inputValue(), usual);
  assert.equal(await said.count(), 0);
});
