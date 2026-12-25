// Every screen of the books at the end of a long day: pressed twice, Enter too early, back and reload in the middle, a wrong month.
// Run: node tests/browser/books-tired.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

const SCREENS = ['books-post', 'books-vouchers', 'books-deposits', 'books-receivables', 'books-journal', 'books-months', 'books-accounts', 'books-voucher', 'books-entry', 'books-opening',
  'reports-trial-balance', 'reports-ledger', 'reports-income', 'reports-balance-sheet', 'reports-cash-book', 'reports-journal', 'reports-vat', 'reports-funds'];

/** Two months with an entry each, both over. A practice business without its own details is made anew at every reload, so it has them. */
const SAMPLE = sampleWith(`
  const monthsAgo = (count) => { const [year, month] = today.split('-').map(Number); return new Date(Date.UTC(year, month - 1 - count, 10)).toISOString().slice(0, 10); };
  await store.batch([
    { op: 'create', contentType: 'staff', id: newId(), data: { Name: 'Sample Owner', Position: 'Owner', UserId: users[0].id } },
    { op: 'create', contentType: 'business', id: newId(), data: { Name: 'Test Builders', Address: 'Sample Town', Kind: 'Construction' } },
  ], { key: newId() });
  await run(books.setUpChart);
  for (const date of [monthsAgo(2), monthsAgo(1)]) await run(books.postEntry, { date, description: 'Rent income', lines: [{ account: '1050', debit: 500 }, { account: '4030', credit: 500 }] });
  MORE`);
const sample = (more = '') => ({ '/demo/index.mjs': SAMPLE['/demo/index.mjs'].replace('MORE', more) });
const own = { extra: sample(), business: 'sample', start: 'books-journal' };

/** How many entries of a type the browser keeps, read past the program. */
const held = (page, type) => page.evaluate(async (wanted) => {
  const names = (await indexedDB.databases()).map(({ name }) => name);
  const lists = await Promise.all(names.map((name) => new Promise((resolve) => {
    const asked = indexedDB.open(name);
    asked.onerror = () => resolve([]);
    asked.onsuccess = () => {
      const db = asked.result;
      const all = [...db.objectStoreNames].map((store) => new Promise((done) => { const read = db.transaction(store).objectStore(store).getAll(); read.onsuccess = () => done(read.result); }));
      Promise.all(all).then((found) => { db.close(); resolve(found.flat()); });
    };
  })));
  return lists.flat().filter((record) => (record?.type ?? '').toLowerCase() === wanted.toLowerCase()).length;
}, type);

/** Two presses before the screen can answer the first. */
const twice = (button) => button.evaluate((element) => { element.click(); element.click(); });
const manila = (page) => page.evaluate(() => new Intl.DateTimeFormat('en-CA', { timeZone: 'Asia/Manila' }).format(new Date()));
const monthsAgo = (today, count, day = 15) => new Date(Date.UTC(Number(today.slice(0, 4)), Number(today.slice(5, 7)) - 1 - count, day)).toISOString().slice(0, 10);

await check('tired-walk', 'every screen of the books opens, comes back after a reload, and lets one go back', async ({ page, main, go, keep }) => {
  assert.equal(SCREENS.length, 18);
  const title = async () => { const heading = main.getByRole('heading', { level: 1 }); await heading.waitFor(); return heading.innerText(); };
  const titles = [];
  for (const screen of SCREENS) {
    const before = await title();
    await go(`#${screen}`);
    await page.waitForFunction((was) => { const h = document.querySelector('main h1'); return h && h.innerText !== was; }, before);
    await main.locator('.loading, [aria-busy="true"]').first().waitFor({ state: 'detached' });
    titles.push(await title());
    await keep(screen);
    await page.reload();
    assert.equal(await title(), titles.at(-1), `${screen} after a reload`);
  }
  assert.equal(new Set(titles).size, SCREENS.length, titles.join(', '));
  for (const wanted of titles.slice(-6, -1).reverse()) {
    await page.goBack();
    await page.waitForFunction((text) => document.querySelector('main h1')?.innerText === text, wanted);
  }
}, own);

await check('tired-entry', 'a journal entry is saved once, whatever is pressed, and nothing typed is lost', async (at) => {
  const { page, main, go, box, button, sees, pick, keep } = at;
  const before = await held(page, 'journal');
  assert.equal(before, 2);
  await go('#books-entry');
  await box('What it is for').press('Enter');
  await box('What it is for').fill('Interest');
  await box('What it is for').press('Enter');
  await sees('Write at least two lines.');
  await keep('early');
  await pick('Account, line 1', 'Cash in bank');
  await box('Debit').fill('75');
  await box('Debit').press('Enter');
  await page.reload();
  await box('What it is for').waitFor();
  assert.deepEqual([await box('What it is for').inputValue(), Number(await box('Debit').inputValue())], ['Interest', 75]);
  await go('#books-journal');
  await button('Write an entry').waitFor();
  await page.goBack();
  await box('What it is for').waitFor();
  assert.equal(await box('What it is for').inputValue(), 'Interest');
  assert.equal(await held(page, 'journal'), before);
  await pick('Account, line 2', 'Bank and card charges');
  await button(/on line 2/).click();
  await twice(button('Save the entry'));
  await page.getByText(/^Entry saved: Interest/).waitFor();
  await page.keyboard.press('F9');
  await page.waitForTimeout(400);
  assert.equal(await held(page, 'journal'), before + 1);
  await keep('saved');
  assert.equal(await box('What it is for').inputValue(), '');

  await go('#books-journal');
  await main.locator('tbody tr').first().getByRole('button').first().click();
  await twice(button('Reverse it'));
  await at.because('Pressed twice');
  await twice(button('Post the reversal'));
  await sees('This entry was reversed', at.dialog);
  await page.waitForTimeout(300);
  assert.equal(await held(page, 'journal'), before + 2);
}, own);

await check('tired-dates', 'a day to come and a day of a closed month are refused in words, and the text stays', async (at) => {
  const { page, go, box, button, sees, pick, keep, main, dialog } = at;
  const today = await manila(page);
  await go('#books-months');
  const close = main.getByRole('button', { name: /^Close (?!the year)/ });
  await close.first().waitFor();
  // Pressed twice, one month is closed and not two.
  await twice(close.first());
  await twice(dialog.last().getByRole('button', { name: /^Close/ }).last());
  await dialog.waitFor({ state: 'detached' });
  await page.waitForTimeout(400);
  assert.equal(await held(page, 'periodClose'), 1);
  await page.reload();
  await sees('Months');
  await main.getByRole('button', { name: /^Reopen/ }).waitFor();
  await keep('months');

  await go('#books-entry');
  await box('What it is for').fill('Wrong month');
  await pick('Account, line 1', 'Cash in bank');
  await box('Debit').fill('10');
  await pick('Account, line 2', 'Bank and card charges');
  await button(/on line 2/).click();
  for (const [date, words] of [[monthsAgo(today, 2), /is closed/], [monthsAgo(today, 3), /is closed already/], [monthsAgo(today, -1), /still to come/], [`2062${today.slice(4)}`, /still to come/]]) {
    await box('Date').fill(date);
    await button('Save the entry').click();
    await sees(words);
    await keep(`refused-${date.slice(0, 7)}`);
    assert.equal(await box('What it is for').inputValue(), 'Wrong month');
  }
  assert.equal(await held(page, 'journal'), 2);
}, own);

await check('tired-papers', 'a voucher and a deposit are saved once, and voided once', async (at) => {
  const { page, go, box, button, sees, pick, keep, dialog, closed, because, main } = at;
  await go('#books-voucher');
  await box('Paid to').press('Enter');
  await box('Paid to').fill('Corner store');
  await box('Paid to').press('Enter');
  assert.equal(await held(page, 'cashVoucher'), 0);
  await keep('voucher-early');
  await box('What for').fill('Water');
  await page.reload();
  await box('What for').waitFor();
  assert.deepEqual([await box('Paid to').inputValue(), await box('What for').inputValue()], ['Corner store', 'Water']);
  await pick('Kind of cost', '6050');
  await box('Amount').fill('80');
  await box('Amount').press('Enter');
  await twice(button(/^Pay PHP/)).catch(() => {});
  await sees(/Voucher CV-/, dialog);
  await page.waitForTimeout(400);
  assert.deepEqual([await held(page, 'cashVoucher'), await held(page, 'journal')], [1, 3]);
  await page.reload();
  await sees(/Voucher CV-/, dialog);
  await twice(button('Void it', dialog));
  await because('Pressed twice');
  await twice(button('Void the voucher'));
  await sees('This voucher is void', dialog);
  await page.waitForTimeout(300);
  assert.equal(await held(page, 'journal'), 4);
  await keep('voucher-void');
  await page.goBack();

  await go('#books-deposits');
  await sees('Bank deposits', main);
  await twice(button('Deposit to the bank'));
  await box('Amount', dialog).press('Enter');
  await box('Amount', dialog).fill('60');
  await page.reload();
  await sees('Bank deposits', main);
  await button('Deposit to the bank').click();
  assert.equal(Number(await box('Amount', dialog).inputValue()), 60);
  await keep('deposit-again');
  await twice(button('Save the deposit'));
  await closed();
  await page.waitForTimeout(400);
  assert.deepEqual([await held(page, 'bankDeposit'), await held(page, 'journal')], [1, 5]);
}, own);

await check('tired-year', 'a year, an account and the opening balances are each kept once', async (at) => {
  const { page, go, box, button, sees, pick, keep, dialog, closed, main } = at;
  const accounts = await held(page, 'account');
  assert.ok(accounts > 20);
  await go('#books-accounts');
  await button('Add an account').click();
  await box('Number', dialog).fill('6999');
  await box('Number', dialog).press('Enter');
  await box('Name', dialog).fill('Odd costs');
  await keep('account');
  await twice(button('Add the account', dialog));
  await closed();
  await page.waitForTimeout(300);
  assert.equal(await held(page, 'account'), accounts + 1);

  await go('#books-opening');
  await box('Description').press('Enter');
  await pick('Account, line 1', 'Cash in bank');
  await box('Debit').fill('1000');
  await page.reload();
  await box('Debit').waitFor();
  assert.equal((await box('Debit').inputValue()).replace(/,|\.00$/g, ''), '1000');
  await twice(button('Save the opening balances'));
  await page.getByText('Opening balances saved').first().waitFor();
  await page.waitForTimeout(300);
  assert.equal(await held(page, 'journal'), 3);
  await keep('opening');
  await page.reload();
  await box('Description').waitFor();
  await pick('Account, line 1', 'Cash in bank');
  await box('Debit').fill('1000');
  await button('Save the opening balances').click();
  await sees(/already posted as/, main);
  assert.equal(await held(page, 'journal'), 3);
}, own);

/** An earlier edition took this date. It is put past the rules, as an upgrade leaves it. */
const WRONG = `
  const odd = await run(books.postEntry, { date: monthsAgo(1), description: 'Typed wrong', lines: [{ account: '1050', debit: 7 }, { account: '4030', credit: 7 }] });
  const all = JSON.parse(JSON.stringify(await store.exportAll()).replaceAll(monthsAgo(1), 'DAY'));
  const year = monthsAgo(2).slice(0, 4);
  const text = JSON.stringify(all, (key, value) => (value && value.id === odd.id && value.data ? { ...value, data: { ...value.data, BusinessDate: year + '-00-05', Period: year + '-00' } } : value));
  await store.importAll(JSON.parse(text.replaceAll('DAY', monthsAgo(1))));`;

await check('tired-wrong-date', 'an entry of a day that does not exist is named, reversed on its own day, and out of the way', async (at) => {
  const { page, go, sees, button, dialog, main, because, keep, closed } = at;
  await go('#books-months');
  await sees('1 entry with a date that is not a day of the calendar');
  await keep('named');
  await main.getByRole('button', { name: /^Close (?!the year)/ }).first().click();
  await dialog.getByRole('button', { name: /^Close/ }).last().click();
  await sees(/is dated [0-9]{4}-00-05, which is not a day of the calendar/, page);
  await keep('refused');
  await page.reload();
  await main.getByRole('button', { name: /^JE-.*, dated [0-9]{4}-00-05$/ }).click();
  await sees('This date is not a day of the calendar', dialog);
  await keep('entry');
  await button('Reverse it', dialog).click();
  await sees(/gets the same date/, dialog.last());
  await because('No such day');
  await button('Post the reversal').click();
  await sees('This entry was reversed', dialog);
  await page.keyboard.press('Escape');
  await closed();
  await go('#books-months');
  await sees('Months');
  await main.getByRole('button', { name: /^Close (?!the year)/ }).first().waitFor();
  assert.equal(await main.getByText('not a day of the calendar').count(), 0);
  await main.getByRole('button', { name: /^Close (?!the year)/ }).first().click();
  await dialog.getByRole('button', { name: /^Close/ }).last().click();
  await dialog.waitFor({ state: 'detached' });
  await main.getByRole('button', { name: /^Reopen/ }).waitFor();
}, { ...own, extra: sample(WRONG) });
