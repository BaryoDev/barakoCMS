// Runs with plain node: node tests/browser/spreadsheets.spec.mjs
// Opens every page of the menu of the sample hotel, the sample shop and the sample builder, presses every "Save as spreadsheet", and reads the files.
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { check } from './pos-browser.mjs';

const WORLD_TIME = /\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;
const SHOP_TIME = /\b\d{4}-\d{2}-\d{2} \d{2}:\d{2}\b/;
const LEAST = { shop: 12, hotel: 12, construction: 5 };

for (const business of Object.keys(LEAST)) {
  await check(`files-${business}`, `every spreadsheet of the ${business} has the time of the shop`, async (shop) => {
    const { page, main, go } = shop;
    // The menu shows the pages of the part that is open, so each part is opened once.
    const inMenu = () => page.evaluate(() => [...document.querySelectorAll('nav a[href^="#"]')].map((a) => a.getAttribute('href').slice(1)));
    const routes = new Set();
    for (const first of await inMenu()) {
      await go(`#${first}`);
      await main.getByRole('heading', { level: 1 }).first().waitFor();
      for (const route of await inMenu()) routes.add(route);
    }
    assert.ok(routes.size > 20, `Only these pages were found: ${[...routes]}`);
    const wrong = [];
    let files = 0;
    let withTime = 0;
    for (const route of routes) {
      await go(`#${route}`);
      await main.getByRole('heading', { level: 1 }).first().waitFor();
      await page.waitForTimeout(700);
      const buttons = main.getByRole('button', { name: /^Save .*spreadsheet/ });
      for (let i = 0; i < await buttons.count(); i += 1) {
        if (await buttons.nth(i).isDisabled()) continue;
        const [file] = await Promise.all([page.waitForEvent('download'), buttons.nth(i).click()]);
        const text = await readFile(await file.path(), 'utf8');
        files += 1;
        if (WORLD_TIME.test(text)) wrong.push(`${route}: ${text.match(WORLD_TIME)[0]}`);
        if (SHOP_TIME.test(text)) withTime += 1;
      }
    }
    assert.deepEqual(wrong, []);
    assert.ok(files >= LEAST[business], `Only ${files} spreadsheets were saved`);
    assert.ok(withTime > 0 || business === 'construction', 'No spreadsheet had a time, so nothing was proven');
    console.log(`     ${business}: ${files} spreadsheets, ${withTime} with a time`);
  }, { role: 'Owner', business, start: 'reports-activity' });
}
