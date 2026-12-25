// From the list of what is low to goods on the shelf in two deliveries, and what is then owed.
import assert from 'node:assert/strict';
import { CORD, cents, check, onHand, orderCordsOnly, runLow } from './inventory-browser.mjs';

async function owed({ go, sees, text }) {
  await go('#reports-payables');
  await sees('Chocolate Hills Hardware');
  const row = /Chocolate Hills Hardware (?:We owe )?([\d,]+\.\d\d)/.exec(await text());
  return cents(row[1]);
}

await check('buy', 'reorder, receive half, receive the rest', async (shop) => {
  const { button, box, go, sees, keep, main, line, page, text } = shop;
  await runLow(shop);
  const before = await owed(shop);
  assert.equal(await onHand(shop, CORD, 'piece'), 2);

  await go('#inventory-reorder');
  await orderCordsOnly(shop);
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
  assert.equal(await onHand(shop, CORD, 'piece'), 3);
  assert.equal(await owed(shop), before + cents('182.00'));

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
  await main.getByRole('radio', { name: 'No, VAT is added' }).check();
  // The order says 182.00 with VAT, so their paper says 182.00 / 1.12 = 162.50 and 19.50 VAT.
  assert.equal(await box(`Cost of ${CORD}`).inputValue(), '162.50');
  await sees(/VAT is PHP 19\.50, so the bill is/);
  await sees('PHP 182.00');
  await keep('receive-vat-added');
  await button('Save the delivery').click();
  await sees(/PHP 182\.00 owed to Chocolate Hills Hardware/, page.locator('body'));
  await sees(/The order is complete/, page.locator('body'));
  await keep('order-complete');
  assert.equal(await onHand(shop, CORD, 'piece'), 4);
  await keep('stock-after');
  assert.equal(await owed(shop), before + cents('364.00'));
  await keep('payables-after');
});
