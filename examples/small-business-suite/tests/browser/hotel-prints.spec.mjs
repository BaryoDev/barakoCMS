// Runs with plain node: node tests/browser/hotel-prints.spec.mjs
// What the papers for work and for the owner have to say: rooms to clean without the broken ones, nights, and money still to come.
import assert from 'node:assert/strict';
import { check } from './hotel-browser.mjs';
import { check as checkTill } from './pos-browser.mjs';

const sheet = async (page, name) => {
  const found = page.locator(`[data-print="${name}"]`).first();
  await found.waitFor();
  const over = await found.evaluate((el) => { const edge = el.getBoundingClientRect().right - parseFloat(getComputedStyle(el).paddingRight) * (el.currentCSSZoom ?? 1); return Math.max(...[...el.querySelectorAll('td, th')].map((cell) => cell.getBoundingClientRect().right)) - edge; });
  assert.ok(over <= 1, `The paper ${name} is ${Math.round(over)} px too narrow for what is on it`);
  assert.doesNotMatch(await found.innerText(), /\[object|undefined|NaN/);
  return found;
};

await check('housekeeping-paper', 'a room out of order is not a room to clean', async (hotel) => {
  const { page, main, dialog, keep, button, box, go, sees, closed } = hotel;
  const state = async (room, name, why) => {
    await main.getByRole('tab', { name: /^All/ }).click();
    await button(`Other conditions for room ${room}`).click();
    await dialog.getByRole('radio', { name }).check();
    if (why) await box(/^Note|^Why/, dialog).fill(why);
    await button(/^Save/, dialog).click();
    await closed();
  };
  await go('#hotel-housekeeping');
  await state('101', /^To clean/);
  await state('102', /^Out of order/, 'No water in the shower');
  await main.getByRole('tab', { name: /^To clean\s*1$/ }).click();
  await keep('to-clean');
  await button('Print rooms to clean').click();
  const paper = await sheet(page, 'housekeeping-list');
  const words = (await paper.innerText()).replace(/\s+/g, ' ');
  assert.match(words, /Rooms to clean: 1 room\./);
  assert.match(words, /Out of order: 1 room\. Not in the list above\..*102 Standard No water in the shower/);
  assert.equal(await paper.locator('table.sheet-table').first().locator('tbody tr').count(), 1);
  const [remarks, all] = await Promise.all([paper.getByRole('columnheader', { name: 'Remarks' }), paper.locator('table.sheet-table').first()].map(async (x) => (await x.boundingBox()).width));
  assert.ok(remarks / all > 0.27, `Remarks takes ${Math.round((remarks / all) * 100)} percent of the paper`);
  await keep('paper');
  await page.keyboard.press('Escape');
  await main.getByRole('tab', { name: /^Out of order\s*1$/ }).click();
  await sees(/No water in the shower/);
  await keep('out-of-order');
  await go('#hotel-desk');
  await main.getByRole('button', { name: /Rooms to clean\s*1/ }).waitFor();
}, { role: 'Supervisor' });

await check('owner-papers', 'nights on the sales paper, and money still to come', async (hotel) => {
  const { page, main, keep, button, box, go } = hotel;
  await go('#reports-booking-sales');
  await button(/^Print/, main).click();
  const sales = await sheet(page, 'booking-sales');
  await sales.getByRole('columnheader', { name: 'Nights' }).waitFor();
  assert.match(await sales.locator('.sheet-table tbody td').first().innerText(), /^\w+.*, BK-\d{4}-\d+$/s);
  const size = await sales.locator('.sheet-table td').first().evaluate((el) => parseFloat(getComputedStyle(el).fontSize) / parseFloat(getComputedStyle(el.closest('.sheet')).fontSize));
  assert.ok(size >= 0.65, `Written at ${size} of the usual size`);
  await keep('sales-by-booking');
  await page.keyboard.press('Escape');

  await go('#reports-room-revenue');
  const last = await box('To').inputValue();
  await box('To').fill(new Date(Date.parse(last) + 9 * 864e5).toISOString().slice(0, 10));
  await main.getByText(/of it is still to come/).waitFor();
  await button(/^Print/, main).click();
  const rooms = await sheet(page, 'room-revenue');
  await rooms.getByText('Of this still to come').waitFor();
  await rooms.getByText('Of these still to come').waitFor();
  await keep('room-revenue');
}, { role: 'Owner', demo: true });

await checkTill('day-count', 'a sale of the till on a bill is not counted among the charges of the hotel', async (shop) => {
  const { page, main, dialog, keep, button, box, go, closed, text } = shop;
  await shop.scanBox.fill('Extra towel');
  await page.keyboard.press('Enter');
  await main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem').first().waitFor();
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'To a room' }).check();
  await box('Room or guest', dialog).fill('Room');
  await page.getByRole('option').first().click();
  await button('Finish the sale', dialog).click();
  await closed();
  await go('#reports-hotel-day');
  await main.getByText('Also on the bills from the till, counted there').waitFor();
  const kinds = await text(main.locator('table').filter({ has: page.locator('caption', { hasText: 'Charges by kind' }) }).locator('tfoot'));
  const figure = main.getByRole('button', { name: /^Charges/ }).first();
  const said = (await text(figure)).match(/(\d+) charges?/)[1];
  assert.equal(said, kinds.match(/\d+/)[0], kinds);
  await figure.click();
  assert.equal(await dialog.locator('table tbody tr').count(), Number(said));
  await keep('charges');
}, { business: 'hotel', role: 'Owner' });
