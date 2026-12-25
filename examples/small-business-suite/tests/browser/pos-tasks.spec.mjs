// Runs with plain node: node tests/browser/pos-tasks.spec.mjs [part of a name]
// What is looked for after the sale and beside it: whose money, who agreed, until when, an old number, and papers that hold what they should.
import assert from 'node:assert/strict';
import { barcode, check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';
const run = (name, ...rest) => (name.includes(wanted) ? check(name, ...rest) : null);
const linesOf = (main) => main.getByRole('list', { name: 'Items in this sale' }).getByRole('listitem');

/** Does something in the page as the owner would on another device: work(store, run) with what it needs in `given`. */
async function asOwner({ page, go }, work, given = {}) {
  await page.evaluate(async () => {
    const { LocalStore } = await import('./engine/local-store.mjs');
    const { list } = LocalStore.prototype;
    LocalStore.prototype.list = function seen(...rest) { globalThis.suiteStore ??= this; return list.apply(this, rest); };
  });
  await go('#pos-accounts');
  await page.waitForFunction(() => globalThis.suiteStore);
  return page.evaluate(async ([text, more]) => {
    const [{ run: submit }, { today }] = await Promise.all([import('./engine/run.mjs'), import('./shell/dates.mjs')]);
    const store = globalThis.suiteStore;
    const before = store.user;
    const owner = (await store.list('staff')).find((s) => s.data.Position === 'Owner');
    store.user = { id: owner.data.UserId, name: owner.data.Name, role: 'Owner', roles: ['Owner'] };
    const ctx = { now: new Date(), businessDate: today(), user: store.user, settings: {}, id: () => crypto.randomUUID() };
    try { return await (0, eval)(`(${text})`)(store, (command, input) => submit(store, command, input, ctx), more); } finally { store.user = before; }
  }, [work.toString(), given]);
}

/** Signs in as somebody else. The sample business is opened again for it, which takes a while on a busy computer. */
async function asPerson({ signAs, main }, role, first) {
  await signAs(role);
  await main.getByText(first).first().waitFor({ timeout: 40000 });
}

/** How many pages of A4 the open preview takes when it is printed. */
async function pagesOf({ page }, name) {
  const sheet = page.locator(`[data-print="${name}"]`).first();
  await sheet.waitFor();
  const tall = await sheet.evaluate((el) => {
    const was = el.style.getPropertyValue('--fit');
    el.style.setProperty('--fit', 1);
    const { height } = el.getBoundingClientRect();
    el.style.setProperty('--fit', was);
    return height;
  });
  // A4 less the margins, at 96 dots an inch.
  return tall / ((297 - 24) / 25.4 * 96);
}

await run('own-day', 'a cashier sees their own day, without cost or profit, on the screen and on paper', async (shop) => {
  const { page, main, keep, go, sees, button, text } = shop;
  await go('#reports-till-day');
  await sees('How the sales were paid');
  await keep('screen');
  assert.doesNotMatch(await text(), /cost|profit/i);
  assert.equal(await main.getByLabel('Cashier', { exact: true }).count(), 0, 'nobody else can be chosen');
  assert.equal(await main.getByText('Your shifts of the day').count(), 1);
  await button(/^Print/, main).click();
  const paper = await text(page.locator('[data-print="till-day"]'));
  assert.match(paper, /Joy Salcedo/);
  assert.doesNotMatch(paper, /cost|profit/i);
  await keep('paper');
  await page.keyboard.press('Escape');
  await go('#pos-shift');
  await button('Earlier shifts').click();
  await page.getByRole('dialog').getByText('Joy Salcedo').first().waitFor();
  const earlier = await text(page.getByRole('dialog'));
  assert.doesNotMatch(earlier, /Nena Bautista|Luis/);
  assert.doesNotMatch(await text(), /cost|profit/i);
});

await run('owner-day', 'the day of all cashiers fits one page', async (shop) => {
  const { main, keep, go, sees, button, box } = shop;
  await go('#reports-till-day');
  await sees('Gross profit');
  await box('Cashier', main).waitFor();
  await keep('screen');
  await button(/^Print/, main).click();
  const pages = await pagesOf(shop, 'till-day');
  assert.ok(pages <= 1, `the paper takes ${pages.toFixed(2)} pages`);
  await keep('paper');
}, { role: 'Owner', start: 'pos-sales' });

await run('agreed', 'the sale shows the old price, who agreed, and the line that was taken off', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, sees, closed, text } = shop;
  await scan('2*CAN-02');
  await scan(barcode(8));
  await linesOf(main).nth(1).waitFor();
  await linesOf(main).first().getByRole('button').click();
  await button('Take it off', dialog).click();
  await box('Why?', dialog).fill('Changed her mind');
  await box('Approved by', dialog).selectOption({ label: 'Nena Bautista' });
  await button('Take it off', dialog).click();
  await closed();
  assert.equal(await linesOf(main).count(), 1);
  await linesOf(main).first().getByRole('button').click();
  await button('Change the price', dialog).click();
  const old = (await text(dialog)).match(/price in the list is ([\d,.]+\d)/)[1];
  await box(/^New price for one/, dialog).fill('20');
  await box('Why?', dialog).fill('Dented');
  await box('Approved by', dialog).selectOption({ label: 'Nena Bautista' });
  await button('Use this price', dialog).click();
  await closed();
  await button(/^Pay/, main).click();
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await button('Open this sale').click();
  await sees('What was sold');
  await keep('sale');
  const wide = await main.locator('.table-scroll').evaluateAll((all) => all.map((el) => el.scrollWidth - el.clientWidth));
  assert.ok(wide.length >= 3, 'the items, the payments and the changes');
  assert.ok(wide.every((over) => over <= 0), `a table stands outside the window: ${wide}`);
  const said = await text();
  for (const word of [`${old} in the list`, 'Dented', 'Line taken off a sale', 'Changed her mind', 'Nena Bautista']) assert.ok(said.includes(word), `the sale should say ${word}: ${said}`);
  assert.equal(await main.getByRole('button', { name: 'Print for the office' }).count(), 0, 'the cashier has no office paper');
  await asPerson(shop, 'Supervisor', 'What was sold');
  await button('Print for the office').click();
  const paper = await text(page.locator('[data-print="sale-office"]'));
  for (const word of ['Price in the list', old, 'Dented', 'Line taken off a sale', 'Changed her mind', 'Nena Bautista']) assert.ok(paper.includes(word), `the paper should say ${word}: ${paper}`);
  await keep('office');
});

await run('alone', 'where the owner allows it, a line is taken off and a typed sale cancelled with only a reason, and both are listed', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed, text } = shop;
  await asOwner(shop, async (store) => {
    const [settings] = await store.list('shopSetting');
    await store.update(settings.id, { ...settings.data, UnsavedNeedsApproval: false });
  });
  await go('#pos-sell');
  await shop.scanBox.waitFor();
  await scan('2*CAN-02');
  await scan('RIC-01');
  await linesOf(main).nth(1).waitFor();
  await linesOf(main).first().getByRole('button').click();
  await button('Take it off', dialog).click();
  assert.equal(await dialog.getByLabel(/Approved by/).count(), 0);
  await button('Take it off', dialog).click();
  await sees('One thing to correct', dialog);
  await box('Why?', dialog).fill('Rice too dear');
  await keep('reason');
  await button('Take it off', dialog).click();
  await closed();
  assert.equal(await linesOf(main).count(), 1);
  await page.keyboard.press('F10');
  await box('Why?', dialog).fill('Forgot her purse');
  await button('Cancel the sale', dialog).click();
  await closed();
  await sees('Ready for the next customer');

  // What is held is saved, so it needs a supervisor as before.
  await scan('CAN-02');
  await linesOf(main).first().waitFor();
  await page.keyboard.press('F7');
  await box('Name to find it by', dialog).fill('Man in green');
  await page.keyboard.press('Enter');
  await closed();
  await page.keyboard.press('F8');
  await dialog.getByRole('listitem').filter({ hasText: 'Man in green' }).getByRole('button', { name: 'Take up' }).click();
  await closed();
  await linesOf(main).first().waitFor();
  await page.keyboard.press('F10');
  await box('Approved by', dialog).waitFor();
  await page.keyboard.press('Escape');
  await closed();

  await asPerson(shop, 'Supervisor', 'Sell');
  await go('#reports-activity');
  await sees('Forgot her purse');
  await keep('activity');
  const said = await text();
  for (const word of ['Joy Salcedo', 'Line taken off a sale', 'Rice too dear', 'Sale cancelled before payment', 'PHP']) assert.ok(said.includes(word), `the activity should say ${word}`);
  for (const action of ['Sale cancelled before payment', 'Line taken off a sale']) {
    await box('What was done').selectOption({ label: action });
    await main.locator('tbody tr').first().getByText(action, { exact: true }).waitFor();
    await page.waitForFunction((only) => [...document.querySelectorAll('main tbody tr')].every((row) => row.innerText.includes(only)), action);
    assert.ok(await main.locator('tbody tr').count() > 0);
    assert.equal(await main.locator('tbody').locator('button, a').count(), 0, `${action}: there is no sale to open, so it must not look like a link`);
  }
});

await run('lowered', 'a lower quantity asks nothing and is listed with who, what, from, to and its worth', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed, text } = shop;
  const setTo = async (name, qty) => {
    await linesOf(main).filter({ hasText: name }).getByRole('button').click();
    await box('Quantity', dialog).fill(qty);
    await keep(`to-${qty}`);
    assert.equal(await dialog.getByLabel(/Approved by|Why/).count(), 0, 'no question');
    await button('Save the quantity', dialog).click();
    await closed();
  };
  await scan('5*CAN-02');
  await scan('4*RIC-01');
  await linesOf(main).nth(1).waitFor();
  await setTo('Corned beef', '3');
  await setTo('Corned beef', '2');
  await setTo('Rice, regular', '1');
  await setTo('Rice, regular', '4');
  await button(/^Pay/, main).click();
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await sees('No change to give');
  await asPerson(shop, 'Supervisor', 'Sell');
  await go('#reports-activity');
  await box('What was done').selectOption({ label: 'Quantity lowered on a sale' });
  await sees('Corned beef 150 g: from 5 to 2 can at 42.00. PHP 126.00 less');
  await keep('activity');
  assert.equal(await main.locator('tbody tr').count(), 1, 'one entry for the corned beef, none for the rice');
  assert.match(await text(main.locator('tbody tr')), /Joy Salcedo/);
  await main.locator('tbody').getByRole('button', { name: /^Open Sale/ }).click();
  await sees('What was sold');
  await sees('Quantity lowered on a sale');
  await keep('sale');
});

await run('usual', 'without that setting a supervisor is asked for a line and for a typed sale', async ({ page, main, dialog, scan, button, box, closed }) => {
  await scan('CAN-02');
  await linesOf(main).first().waitFor();
  await linesOf(main).first().getByRole('button').click();
  await button('Take it off', dialog).click();
  await box('Approved by', dialog).waitFor();
  await page.keyboard.press('Escape');
  await closed();
  await page.keyboard.press('F10');
  await box('Approved by', dialog).waitFor();
});

await run('due', 'a sale on account is due after the days of the customer, and after the days of the shop for others', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed } = shop;
  await asOwner(shop, async (store) => {
    const found = (await store.list('customer')).find((c) => c.data.LastName === 'Digal');
    await store.update(found.id, { ...found.data, DaysToPay: 30 });
  });
  const inDays = (count) => page.evaluate(async (n) => { const { addDays, today } = await import('./shell/dates.mjs'); return addDays(today(), n); }, count);
  for (const [name, days] of [['Marites', 30], ['Tonyo', 15]]) {
    await go('#pos-sell');
    await shop.scanBox.waitFor();
    await scan('CAN-02');
    await linesOf(main).first().waitFor();
    await button(/^Customer/, main).click();
    await box('Find a customer', dialog).fill(name);
    await page.keyboard.press('Enter');
    await closed();
    await button(/^Pay/, main).click();
    await dialog.getByRole('radio', { name: 'On account' }).check();
    assert.equal(await box('To be paid by', dialog).inputValue(), await inDays(days), name);
    await keep(`due-${days}`);
    await button('Finish the sale', dialog).click();
    await closed();
    await sees('No change to give');
  }
});

await run('number', 'an old sale number is found on any day', async (shop) => {
  const { main, keep, go, sees, button, box, text } = shop;
  await go('#pos-sales');
  await box('Search').fill('1');
  await sees(/Found on (an)?other days?/);
  await keep('digits');
  const [number] = (await text()).match(/S-\d{4}-000001/);
  await box('Search').fill(number);
  await sees('Found on another day');
  await keep('whole');
  await button(new RegExp(`^Open sale.*${number}`)).click();
  await sees(`Sale ${number}`);
  await go('#pos-sales');
  await box('Search').fill('999999');
  await sees('No sale has the number 999999');
  await keep('none');
  assert.equal(await main.getByText(/Found on/).count(), 0);
});

await run('register', 'a senior sale of the till stands in the discount register of the shop', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, sees, closed, text } = shop;
  await scan('10*MED-01');
  await linesOf(main).first().waitFor();
  await button(/^Discount/, main).click();
  await button(/Senior citizen/, dialog).click();
  await box('Senior ID number', dialog).fill('osca-909');
  await box('Name on the ID', dialog).fill('Corazon Dela Pena');
  await page.keyboard.press('Enter');
  await closed();
  await button(/^Pay/, main).click();
  await button(/^Exact/, dialog).click();
  await page.keyboard.press('Enter');
  await closed();
  await asPerson(shop, 'Bookkeeper', 'Sell is not open to your role');
  assert.ok(await page.evaluate(async () => (await import('./shell/registry.mjs')).visibleParts('Bookkeeper', ['pos', 'inventory', 'books']).some((p) => p.screens.some((s) => s.route === 'reports-discounts'))), 'it is in the menu of a shop');
  await shop.go('#reports-discounts');
  await sees('OSCA-909');
  await sees('Corazon Dela Pena');
  await keep('screen');
  const wide = await main.locator('.table-scroll').evaluateAll((all) => all.map((el) => el.scrollWidth - el.clientWidth));
  assert.ok(wide.length > 0 && wide.every((over) => over <= 0), `the amounts stand outside the window: ${wide}`);
  await button(/^Print/, main).click();
  assert.match(await text(page.locator('[data-print="discount-register"]')), /OSCA-909/);
  await keep('paper');
});

await run('never-stocked', 'an item that never had stock is said to have none', async (shop) => {
  const { main, keep, scan, go, sees } = shop;
  await asOwner(shop, async (store, submit) => {
    const { addItem } = await import('/parts/inventory/commands.mjs');
    await submit(addItem, { code: 'NEW-77', name: 'Plastic chair', unit: 'piece', price: 250, cost: 180, kind: 'Goods', vat: 'Vatable' });
  });
  await go('#pos-sell');
  await shop.scanBox.waitFor();
  await scan('16*NEW-77');
  await linesOf(main).first().waitFor();
  await sees('None on hand');
  await keep('line');
});

await run('method', 'what was wrong with one way to pay is not said of another', async (shop) => {
  const { page, main, dialog, keep, scan, button, box, go, sees, closed } = shop;
  await scan('CAN-02');
  await linesOf(main).first().waitFor();
  await button(/^Pay/, main).click();
  await button('Finish the sale', dialog).click();
  await sees('One thing to correct', dialog);
  await dialog.getByRole('radio', { name: 'GCash' }).check();
  await box('Reference number', dialog).waitFor();
  await keep('changed');
  assert.equal(await dialog.getByText(/thing(s)? to correct/).count(), 0);
  await box('Reference number', dialog).fill('GC1');
  await dialog.getByRole('radio', { name: 'Card', exact: true }).check();
  assert.equal(await box('Approval code on the slip', dialog).inputValue(), 'GC1', 'what was typed stays');
  await page.keyboard.press('Escape');
  await closed();
  await go('#pos-accounts');
  await button(/^Open Marites/, main).click();
  await button('Collect a payment').click();
  await button('Save the payment', dialog).click();
  await sees('One thing to correct', dialog);
  await dialog.getByRole('radio', { name: 'GCash' }).check();
  assert.equal(await dialog.getByText(/thing(s)? to correct/).count(), 0);
});

await run('papers', 'the items are printed in order with their share, and the shift report leaves the payments out', async (shop) => {
  const { page, main, dialog, keep, button, go, sees, text, closed } = shop;
  await go('#reports-till-sales');
  await main.getByRole('tab', { name: 'By item' }).click();
  await main.locator('table tbody tr').nth(3).waitFor();
  await keep('items');
  await button(/^Print/, main).click();
  const paper = page.locator('[data-print="till-sales"]');
  await paper.waitFor();
  const heads = await paper.locator('.sheet-table th').allInnerTexts();
  const cell = (row, title) => row.locator('td').nth(heads.indexOf(title)).innerText();
  const rows = await paper.locator('.sheet-table > tbody > tr').all();
  assert.ok(rows.length > 5);
  const sales = [];
  for (const row of rows) sales.push(Number((await cell(row, 'Sales')).replace(/,/g, '')));
  assert.deepEqual(sales, [...sales].sort((a, b) => b - a), 'the item that sold most comes first');
  assert.match(await cell(paper.locator('.sheet-table > tfoot > tr'), 'Profit %'), /^\d+(\.\d)?%$/);
  await keep('items-paper');
  await page.keyboard.press('Escape');
  await closed();

  await go('#reports-till-shifts');
  await main.getByRole('button', { name: /SH-/ }).nth(1).click();
  await sees('Payments in this shift');
  await button('Print the shift report').click();
  await button('Full page', dialog).click();
  const pages = await pagesOf(shop, 'shift-report');
  assert.ok(pages <= 1, `the shift report takes ${pages.toFixed(2)} pages`);
  assert.doesNotMatch(await text(page.locator('[data-print="shift-report"]')), /PAY-/);
  await keep('shift-paper');
  await page.keyboard.press('Escape');
  await closed();
  await button('Print this list').click();
  assert.match(await text(page.locator('[data-print="shift-payments"]')), /PAY-/);
  await keep('payments-paper');
}, { role: 'Owner', start: 'pos-sales' });

await run('back', 'after Back the till lists stand as they were chosen, and a till report says when its days come from another report', async (shop) => {
  const { page, main, box, go, sees, keep } = shop;
  await asPerson(shop, 'Supervisor', 'Sell');
  const period = (name) => main.getByRole('button', { name, exact: true });
  const chosen = (name) => main.getByRole('button', { name, exact: true, pressed: true }).waitFor();
  const CARRIED = 'you chose on another report';

  await go('#pos-sales');
  await period('This month').click();
  await box('Search').fill('S-2026');
  await main.locator('tbody').getByRole('button').first().click();
  await sees('What was sold');
  await page.goBack();
  await chosen('This month');
  assert.equal(await box('Search').inputValue(), 'S-2026');

  await go('#pos-accounts');
  await main.getByRole('radio', { name: 'All customers' }).check();
  await go('#pos-sales');
  await page.goBack();
  await main.getByRole('radio', { name: 'All customers', checked: true }).waitFor();

  await go('#reports-till-sales');
  await period('Last month').click();
  await main.getByRole('tab').nth(1).click();
  assert.equal(await main.getByText(CARRIED).count(), 0, 'the days were chosen here');
  await go('#reports-activity');
  await sees(CARRIED);
  await page.goBack();
  await chosen('Last month');
  await main.getByRole('tab', { selected: true }).waitFor();
  assert.equal(await main.getByRole('tab').nth(1).getAttribute('aria-selected'), 'true');

  await go('#pos-sales');
  await go('#reports-till-sales');
  await sees(CARRIED);
  await chosen('Last month');
  await keep('carried');
  await main.getByRole('button', { name: 'Show this month' }).click();
  await chosen('This month');
});
