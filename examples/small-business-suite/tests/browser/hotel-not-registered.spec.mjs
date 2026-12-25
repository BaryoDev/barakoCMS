// Runs with plain node: node tests/browser/hotel-not-registered.spec.mjs
// The practice hotel without a VAT registration: no screen and no paper of the hotel may speak of VAT.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { check } from './hotel-browser.mjs';
import { serve } from './server.mjs';

const seed = await readFile(new URL('../../web/demo/hotel.mjs', import.meta.url), 'utf8');
const unregistered = seed.replace('VatRegistered: true', 'VatRegistered: false');
assert.notEqual(unregistered, seed);
const site = await serve({ extra: { '/demo/hotel.mjs': unregistered } });
const REPORTS = ['hotel-day', 'shifts', 'room-revenue', 'sales-kind', 'booking-sales', 'guest-ledger', 'discounts', 'voids', 'agents', 'activity'];

await check('novat', 'a hotel that is not registered shows no VAT', async ({ page, main, dialog, keep, button, go, text }) => {
  const clean = async (what, scope) => assert.doesNotMatch(await text(scope), /\bVAT\b/, what);
  const printed = async (what, sizes) => {
    for (const size of sizes ?? [null]) {
      await button(/^Print/, main).click();
      if (size) await button(size, dialog).click();
      await page.locator('[data-print]').first().waitFor();
      await clean(`${what} on paper, ${size ?? 'full page'}`, dialog);
      await page.keyboard.press('Escape');
      await dialog.waitFor({ state: 'detached' });
    }
  };
  for (const id of REPORTS) {
    await go(`#reports-${id}`);
    await main.locator('table tbody tr, .cards > *').first().waitFor();
    await clean(id);
    if (['hotel-day', 'sales-kind', 'discounts'].includes(id)) await keep(id);
    await printed(id, id === 'hotel-day' ? ['Full page', 'Small roll'] : null);
  }
  await go('#reports-hotel-day');
  await button(/^Charges/, main).click();
  await dialog.locator('table tbody tr, .cards > *').first().waitFor();
  await clean('the charges of the day', dialog);
  await page.keyboard.press('Escape');
  await go('#reports-shifts');
  await main.getByRole('button', { name: /SH-/ }).nth(1).click();
  await page.getByText(/^Sales of/).waitFor();
  await clean('a shift');
  await button('Print the shift report').click();
  await button('Full page', dialog).click();
  await page.locator('[data-print]').first().waitFor();
  await clean('a shift on paper', dialog);
  await page.keyboard.press('Escape');
  await go('#reports-discounts');
  await main.getByRole('button', { name: /^Open the bill (or sale )?of/ }).first().click();
  await page.getByText('How the total is made up').waitFor();
  await clean('the bill');
  await keep('bill');
  await printed('the bill', [/^Bill, full page/, /^Bill, small roll/]);
}, { role: 'Owner', demo: true, site });
await site.close();
