// From the list of what is low to goods on the shelf in two deliveries, and what is then owed.
import assert from 'node:assert/strict';
import { check } from './inventory-browser.mjs';

const CORD = 'Extension cord 3 m';

async function owed({ go, sees, text }) {
  await go('#reports-payables');
  await sees('Chocolate Hills Hardware');
  const row = /Chocolate Hills Hardware (?:We owe )?([\d,]+\.\d\d)/.exec(await text());
  return row?.[1];
}

async function onHand({ go, page, sees, text }) {
  await go('#inventory-stock');
  await page.getByPlaceholder('Scan, or type a name or code').fill('extension');
  await sees(CORD);
  return /(\d+) piece/.exec(await text())?.[1];
}

await check('buy', 'reorder, receive half, receive the rest', async (shop) => {
  const { button, box, go, sees, keep, main, line, page, text } = shop;
  assert.equal(await owed(shop), '2,846.00');
  assert.equal(await onHand(shop), '2');

  await go('#inventory-reorder');
  await line(CORD).waitFor();
  await keep('reorder');
  await button(/Make 1 order, PHP 364\.00/).click();
  await sees('1 order made for 1 item', page.locator('body'));
  await sees('Nothing was received yet');
  await keep('order');

  await button(/Receive a delivery/, main).click();
  await line(CORD).waitFor();
  assert.equal(await box(`Came now: ${CORD}`).inputValue(), '2');
  await box(`Came now: ${CORD}`).fill('1');
  await box('Their delivery or invoice number').fill('DR-501');
  assert.match(await text(line(CORD)), shop.phone ? /Ordered 2 Came before 0 .*Still to come 1/ : /2 0 .*1/);
  await keep('receive-half');
  await button('Save the delivery').click();
  await sees(/PHP 182\.00 owed to Chocolate Hills Hardware/, page.locator('body'));
  await sees('1 item still to come');
  await sees('Partly received');
  await keep('order-half');
  assert.equal(await onHand(shop), '3');
  assert.equal(await owed(shop), '3,028.00');

  await go('#inventory-receive');
  await main.getByText('Chocolate Hills Hardware').first().click();
  await line(CORD).waitFor();
  assert.equal(await box(`Came now: ${CORD}`).inputValue(), '1');
  await box(`Came now: ${CORD}`).fill('3');
  await box('Their delivery or invoice number').fill('DR-502');
  await button('Save the delivery').click();
  await sees('Say why more is accepted.');
  await keep('receive-too-many');
  await box(`Came now: ${CORD}`).fill('1');
  await button('Save the delivery').click();
  await sees(/The order is complete/, page.locator('body'));
  await keep('order-complete');
  assert.equal(await onHand(shop), '4');
  await keep('stock-after');
  assert.equal(await owed(shop), '3,210.00');
  await keep('payables-after');
});
