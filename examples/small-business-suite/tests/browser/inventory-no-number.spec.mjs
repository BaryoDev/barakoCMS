// Only the server gives numbers. This walks the stock screens while nothing has one yet, the way it is after hours without internet, and reads every page.
import assert from 'node:assert/strict';
import { CORD, check, orderCordsOnly, runLow } from './inventory-browser.mjs';

const noNumbers = (page) => page.evaluate(async () => {
  const { LocalStore } = await import('./engine/local-store.mjs');
  const { list, get } = LocalStore.prototype;
  const without = (entry) => { if (!entry?.data) return entry; const { Number: _, ...data } = entry.data; return { ...entry, data }; };
  LocalStore.prototype.list = async function unnumbered(...asked) {
    const found = await list.apply(this, asked);
    return Object.assign(found.map(without), { total: found.total, capped: found.capped });
  };
  LocalStore.prototype.get = async function unnumbered(id) { return without(await get.call(this, id)); };
});

/** Reads what is on the page now, and at the end says every place that was wrong and not only the first. */
function reader(page) {
  const wrong = [];
  let pages = 0;
  return {
    async read(place) {
      await page.waitForTimeout(300);
      pages += 1;
      const said = await page.evaluate(() => [document.title, ...[...document.querySelectorAll('body *')].flatMap((node) => [node.getAttribute('aria-label'), node.getAttribute('title'),
        ...[...node.childNodes].filter((n) => n.nodeType === 3 && !['SCRIPT', 'STYLE'].includes(node.tagName)).map((n) => n.data)])].filter((text) => /undefined|\bnull\b|NaN/.test(text ?? '')));
      wrong.push(...said.map((text) => `${place}: ${text.trim()}`));
    },
    finish(atLeast) { assert.ok(pages >= atLeast, `only ${pages} places were read`); assert.deepEqual([...new Set(wrong)], []); },
  };
}

await check('no-number-buy', 'an order and its delivery without a number are named in words', async (shop) => {
  const { box, button, go, main, page, line, sees } = shop;
  await runLow(shop);
  await noNumbers(page);
  const { read, finish } = reader(page);
  await go('#inventory-reorder');
  await orderCordsOnly(shop);
  await button(/Make 1 order/).click();
  await sees('Nothing was received yet');
  await read('order');
  await shop.keep('order');
  await button(/Receive a delivery/, main).click();
  await line(CORD).waitFor();
  await read('receive against the order');
  await box(`Came now: ${CORD}`).fill('1');
  await button('Save the delivery').click();
  await sees('Partly received');
  await read('order, partly received');
  for (const [place, words] of [['orders', 'Chocolate Hills'], ['receipts', 'Chocolate Hills'], ['receive', 'Chocolate Hills'], ['suppliers', 'Chocolate Hills']]) {
    await go(`#inventory-${place}`);
    await sees(new RegExp(words));
    await read(place);
  }
  await go('#inventory-receipts');
  await main.getByText(/Chocolate Hills/).first().click();
  await sees(CORD);
  await read('receipt');
  await shop.keep('receipt');
  await button(/Send|Return/, main).click();
  await read('send back');
  for (const place of ['payables', 'supplier-purchases', 'purchases']) {
    await go(`#reports-${place}`);
    await read(`report ${place}`);
  }
  await go('#inventory-stock');
  await main.getByPlaceholder('Scan, or type a name or code').fill(CORD);
  await main.getByText(CORD).first().click();
  await read('item');
  finish(12);
});

await check('no-number-count', 'a count, a move and an opened pack without a number are named in words', async (shop) => {
  const { box, button, closed, dialog, go, line, main, page, pick, sees } = shop;
  await noNumbers(page);
  const { read, finish } = reader(page);
  await go('#inventory-count');
  await line('Banana ketchup').waitFor();
  await pick('Go to an item', 'bleach');
  await box('Counted: Bleach 500 ml').fill('3');
  await button('Save the count of 1 item').click();
  await sees('What explains the differences?');
  await read('count, before posting');
  await shop.keep('count');
  await box('What explains the differences?').fill('Two bottles leaked');
  await button('Post 1 difference').click();
  await sees(/is posted/, page.locator('body'));
  await read('count, posted');
  await go('#inventory-count');
  await line('Banana ketchup').waitFor();
  await read('counts');
  await go('#inventory-adjustments');
  const count = main.getByText('Number follows').first();
  await count.waitFor();
  await read('adjustments');
  await count.click();
  await dialog.waitFor();
  await read('one adjustment');
  await page.keyboard.press('Escape');
  await closed();

  await go('#inventory-transfer');
  await box('From').selectOption({ label: 'Store' });
  await box('To').selectOption({ label: 'Stock room' });
  await pick('Add an item', 'bleach');
  await box('Move Bleach 500 ml').fill('2');
  await button('Move to Stock room').click();
  await sees(/1 item moved to Stock room/, page.locator('body'));
  await read('transfer');

  await go('#inventory-packs');
  await button('Add a pack').click();
  await pick('The pack', 'ketchup');
  await pick('What is inside', 'bleach');
  await box('How many are inside', dialog).fill('6');
  await button('Save the pack', dialog).click();
  await closed();
  await button(/^Open Banana ketchup/).click();
  await box('How many packs', dialog).fill('1');
  await button('Open it', dialog).click();
  await sees(/1 pack opened/, page.locator('body'));
  await closed();
  await read('packs');
  await shop.keep('packs');
  finish(7);
});
