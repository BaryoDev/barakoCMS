// One amount for more unpaid sales than one save holds, and what the dialog says when a save in the middle is refused. Run: node tests/browser/pay-in-parts.spec.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { check } from './construction-browser.mjs';
import { WEB } from './server.mjs';

const SALES = 60;
/** A shop where Pedro Digal bought 60 times on account for 30.00. */
const shop = `import * as stock from '../parts/inventory/commands.mjs';
  import * as till from '../parts/pos/commands.mjs';
  import { create } from '../parts/inventory/commands/common.mjs';
  import { setUpShop, submit, workAs } from './shop.mjs';
  export const businesses = [{ id: 'sample', name: 'Sample Store', place: 'Sample Town', parts: ['pos', 'inventory', 'books'], async seed(store, { users, newId, today }) {
    const { methods, staff, store: place } = await setUpShop(store, { day: today, id: newId, users });
    const owner = users.find((user) => user.roles.includes('Owner'));
    return workAs(store, owner, async () => {
      const ctx = { now: new Date(), businessDate: today, user: owner, tenant: {}, shift: null, settings: {}, id: newId };
      const run = (command, input) => submit(store, command, input, ctx);
      const { id: item } = await run(stock.addItem, { code: 'A', name: 'Rice', unit: 'kilo', price: 30, cost: 20, opening: { location: place, qty: 500 } });
      const customer = newId();
      await store.batch([create('customer', customer, { LastName: 'Digal', FirstName: 'Pedro', CreditLimit: 5000 })]);
      ctx.shift = (await run(till.openShift, { drawer: 'Store', cashier: staff.Owner, openingCash: 1000, businessDate: today })).id;
      for (let count = 0; count < ${SALES}; count++) await run(till.sell, { customer, lines: [{ item, qty: 1 }], payments: [{ method: methods.OnCredit }] });
      return { shift: ctx.shift };
    });
  } }];`;

const SENDS = 'const answer = await store.batch(steps, { key });';
const engine = readFileSync(new URL('engine/run.mjs', new URL(`file://${WEB}/`)), 'utf8');
assert.ok(engine.includes(SENDS), 'the engine sends its saves in another way now');
/** The third save with money in it is refused, once. */
const refusing = engine.replace(SENDS, `if (steps.some((step) => step.contentType === 'payment') && (globalThis.saves = (globalThis.saves ?? 0) + 1) === globalThis.refuse) throw new StoreError(422, 'This shift is closed. Open a shift first.');
      ${SENDS}`);
const settings = { extra: { '/demo/index.mjs': shop, '/engine/run.mjs': refusing }, business: 'sample' };

/** What was taken for each sale, as the lists show it. */
async function nothingLeft({ go, main }) {
  await go('#books-receivables');
  await main.getByRole('heading', { name: 'Owed by customers', level: 1 }).waitFor();
  await main.getByText('Nobody owes anything').first().waitFor();
}

await check('parts-till', 'sixty sales are paid with one amount at the till, and a refusal in the middle says what is saved', async (at) => {
  const { page, main, dialog, button, box, sees, keep, closed } = at;
  await main.locator('tbody tr').filter({ hasText: 'Digal' }).first().getByRole('button').first().click();
  await button(/^Collect/, main).click();
  await dialog.getByText('PHP 1,800.00 is owed').waitFor();
  await page.evaluate(() => { globalThis.refuse = 2; });
  await box('Cash received', dialog).fill('2000');
  await button('Save the payment', dialog).click();
  await dialog.getByText('PHP 750.00 of this payment is saved').waitFor();
  await sees(/25 in all.*What is saved is not taken again/, dialog);
  await sees(/This shift is closed/, dialog);
  assert.deepEqual([await box('Amount to pay', dialog).inputValue(), await box('Cash received', dialog).inputValue()], ['1,050.00', '1,250.00']);
  assert.equal(await page.getByText(/collected from/).count(), 0);
  await keep('refused');
  await button('Save the payment', dialog).click();
  await closed();
  await page.getByText('PHP 1,800.00 collected from').first().waitFor();
  await page.getByText(/Give PHP 200\.00 change\. Nothing is owed any more\./).first().waitFor();
  await keep('paid');
  await nothingLeft(at);
}, { ...settings, start: 'pos-accounts' });

await check('parts-books', 'the same in Customer accounts of the books', async (at) => {
  const { page, main, dialog, button, sees, keep, closed } = at;
  await main.locator('tbody tr').filter({ hasText: 'Digal' }).first().getByRole('button').first().click();
  await button('Receive a payment', main).click();
  await page.evaluate(() => { globalThis.refuse = 3; });
  await button(/^Save the payment of PHP 1,800\.00/, dialog).click();
  await dialog.getByText('PHP 1,500.00 of this payment is saved').waitFor();
  await sees(/50 in all/, dialog);
  await dialog.getByRole('button', { name: 'Save the payment of PHP 300.00' }).waitFor();
  await keep('refused');
  await button('Save the payment of PHP 300.00', dialog).click();
  await closed();
  await page.getByText('PHP 1,800.00 received from').first().waitFor();
  await nothingLeft(at);
}, { ...settings, start: 'books-receivables' });
