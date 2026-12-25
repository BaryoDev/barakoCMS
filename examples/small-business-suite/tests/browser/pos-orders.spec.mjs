// Runs with plain node: node tests/browser/pos-orders.spec.mjs [part of a name]
// A sale the shop delivers with its two papers, goods put aside until they are paid, and a sale on the bill of a hotel room.
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';
const run = (name, ...rest) => (name.includes(wanted) ? check(name, ...rest) : null);
const linesOf = (main) => main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem');

async function chooseCustomer({ page, dialog, button, box, closed }, name, scope) {
  await button(scope === dialog ? 'Choose the customer' : /^Customer/, scope).click();
  await box('Find a customer', dialog).fill(name);
  await page.keyboard.press('Enter');
  await closed();
}

await run('delivery', 'a sale is delivered, with a sales order and a delivery slip', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, sees, closed, text, go } = shop;
  await scan('5*RIC-01');
  await scan('CAN-02');
  await linesOf(main).nth(1).waitFor();
  await button('Delivery', main).click();
  await sees('Who are the goods for?', dialog);
  await chooseCustomer(shop, 'Rowena', dialog);
  await button('Delivery', main).click();
  await box('Deliver to', dialog).fill('Purok 3, Poblacion Norte, Loboc');
  await box('Instruction for the driver', dialog).fill('Blue gate, call first');
  await keep('ask');
  await button('Deliver this sale', dialog).click();
  await closed();
  await sees('Purok 3, Poblacion Norte, Loboc');
  await keep('ticket');
  await page.keyboard.press('F9');
  await box('Cash received', dialog).waitFor();
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await button('Sales order', main).click();
  const order = page.locator('[data-print="sales-order"]');
  await order.waitFor();
  const paper = await text(order);
  for (const said of ['Pacatang, Rowena', 'Purok 3, Poblacion Norte, Loboc', 'Blue gate, call first', 'Payment', 'Cash', 'RIC-01', 'CAN-02', 'Prepared by', 'Not an official receipt']) assert.ok(paper.includes(said), `the sales order should say ${said}: ${paper}`);
  await keep('sales-order');
  await page.keyboard.press('Escape');
  await closed();
  await button('Open this sale').click();
  await sees('What was sold');
  await sees('Blue gate, call first');
  await keep('sale');
  await button('Delivery slip', main).click();
  await box('Vehicle', dialog).fill('Multicab');
  await button('Show the slip', dialog).click();
  const slip = page.locator('[data-print="delivery-slip"]');
  await slip.waitFor();
  const said = await text(slip);
  for (const one of ['RIC-01', 'Multicab', 'Time out', 'Received by']) assert.ok(said.includes(one), `the delivery slip should say ${one}: ${said}`);
  assert.doesNotMatch(said, /Amount|Total/);
  await keep('delivery-slip');
  await page.keyboard.press('Escape');
  await closed();
  await go('#pos-sales');
  await button(/^Filter/).click();
  await box('Delivery', main).selectOption('For delivery');
  await sees(/^For delivery, /);
  await keep('sales');
});

await run('layaway', 'goods are put aside, paid in parts, handed over, and another layaway is cancelled', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, sees, closed, text, go } = shop;
  const start = async () => {
    await scan('3*CAN-02');
    await linesOf(main).first().waitFor();
    await chooseCustomer(shop, 'Rowena', main);
    await button('Layaway', main).click();
    await sees('Layaway for Rowena Pacatang', dialog);
  };
  await start();
  await box('Deposit now', dialog).fill('50');
  await box('Cash received', dialog).fill('100');
  await sees('Change 50.00', dialog);
  await keep('start');
  await button('Put the goods aside', dialog).click();
  await closed();
  await sees('Goods put aside');
  await sees('Left to pay');
  await button('Add a deposit').click();
  await box('Deposit', dialog).fill('20');
  await button('Save the deposit', dialog).click();
  await closed();
  await sees('70.00');
  await keep('one');
  await button('Hand over the goods', main).click();
  await box('Cash received', dialog).waitFor();
  assert.equal(await dialog.getByText('To a room').count(), 0);
  await keep('hand-over');
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await sees('What was sold');
  await sees('Finished');

  await go('#pos-sell');
  await start();
  await button('Put the goods aside', dialog).click();
  await closed();
  await sees('Goods put aside');
  await go('#pos-layaways');
  await sees('Paid so far');
  await keep('list');
  await main.getByRole('button', { name: /^Open/ }).first().click();
  await sees('Goods put aside');
  await button('Cancel the layaway', main).click();
  await box('Why?', dialog).fill('Changed her mind');
  await box('Approved by', dialog).selectOption({ label: 'Nena Bautista' });
  await keep('cancel');
  await dialog.getByRole('button', { name: /^(Cancel the layaway|Give back)/ }).click();
  await closed();
  await sees('This layaway was cancelled');
  assert.match(await text(), /Changed her mind/);
});

await run('room', 'a sale is charged to a room and is on the bill of the guest', async (shop) => {
  const { page, main, dialog, keep, button, box, sees, closed, text, go } = shop;
  await shop.scanBox.fill('Extra towel');
  await page.keyboard.press('Enter');
  await linesOf(main).first().waitFor();
  await page.keyboard.press('F9');
  await dialog.getByRole('radio', { name: 'To a room' }).check();
  await button('Finish the sale', dialog).click();
  await sees('Choose the room or the guest.', dialog);
  await box('Room or guest', dialog).fill('Room');
  const guest = page.getByRole('option').first();
  await guest.waitFor();
  const [booking] = (await guest.innerText()).match(/BK-[\d-]+/);
  await guest.click();
  await keep('pay');
  await button('Finish the sale', dialog).click();
  await closed();
  await button('Open this sale').click();
  await sees('What was sold');
  await sees('To a room');
  const number = (await main.getByRole('heading', { level: 1 }).innerText()).replace('Sale ', '');
  await keep('sale');

  await go('#hotel-bookings');
  await box('Search', main).fill(booking);
  await sees('1 booking');
  await main.getByRole('button', { name: /^Open/ }).first().click();
  await sees(`From the till, sale ${number}`);
  assert.match(await text(), /From the till, with VAT on its own slip/);
  await keep('bill');
}, { business: 'hotel', role: 'Front desk' });

await run('warned', 'the cashier is told before and after giving back more cash than the drawer holds', async (shop) => {
  const { main, dialog, keep, scan, button, box, sees, closed } = shop;
  await scan('150*RIC-01');
  await linesOf(main).first().waitFor();
  await button(/^Pay/, main).click();
  await dialog.getByRole('radio', { name: 'GCash' }).check();
  await box('Reference number', dialog).fill('GC777');
  await dialog.getByRole('button', { name: /^(Finish|Receive|Add)/ }).first().click();
  await closed();
  await button('Open this sale').click();
  await sees('What was sold');
  await button('Take goods back').click();
  await button('Everything', dialog).click();
  await box('Why does it come back?', dialog).fill('Wrong rice');
  await dialog.getByRole('radio', { name: 'Cash', exact: true }).check();
  await sees(/more cash went out of this drawer than was in it/, dialog);
  await keep('warned');
  await box('Approved by', dialog).selectOption({ index: 1 });
  await button(/^Give back/, dialog).click();
  await closed();
  await sees(/more cash went out of this drawer than was in it/, shop.page);
});
