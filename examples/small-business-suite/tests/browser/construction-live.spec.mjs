// The projects and the books on a real server, by the people who do that work: a Site engineer and a Bookkeeper, neither of them the owner.
// tools/setup-business.mjs prepares the server with --kind construction and a staff list. It makes entries, so use a server made for trying.
//
//   SUITE_API=http://127.0.0.1:5005 SUITE_PASSWORDS=<file> SUITE_OWNER=olga SUITE_ENGINEER=sita SUITE_KEEPER=berto \
//     node tests/browser/construction-live.spec.mjs
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { ApiStore } from '../../web/engine/api-store.mjs';
import { run } from '../../web/engine/run.mjs';
import { packageDocument } from '../../web/package/suite.mjs';
import * as commands from '../../web/parts/construction/commands.mjs';
import { addDays, today } from '../../web/shell/dates.mjs';
import { PasswordFile, STAFF_DOMAIN } from '../../tools/setup-business.mjs';
import { check } from './construction-browser.mjs';

const { SUITE_API, SUITE_PASSWORDS, SUITE_OWNER = 'olga', SUITE_ENGINEER = 'sita', SUITE_KEEPER = 'berto' } = process.env;
if (!SUITE_API || !SUITE_PASSWORDS) throw new Error('Set SUITE_API and SUITE_PASSWORDS. The top of this file says what they are.');
const passwords = new PasswordFile(SUITE_PASSWORDS);
const person = (name) => ({ api: SUITE_API, person: name, password: passwords.for(name), staffDomain: STAFF_DOMAIN });

const owner = new ApiStore({ baseUrl: SUITE_API, packageDocument, timeoutMs: 120_000 });
await owner.login(`${SUITE_OWNER}@${STAFF_DOMAIN}`, passwords.for(SUITE_OWNER));
const does = async (command, input) => (await run(owner, command, input, { now: new Date(), businessDate: today(), user: owner.user, shift: null, settings: {}, id: randomUUID })).result;

const stamp = randomUUID().slice(0, 4);
const nameOf = (what, width) => `${what} ${stamp}-${width}`;
const WIDTHS = [1280, 390];

const lots = (count) => Array.from({ length: count }, (_, n) => ({ division: `Floor ${(n % 6) + 1}`, description: `Work ${n + 1}`, unit: 'lot', qty: 1, material: 100 }));
async function addLong(name, count) {
  const { id: project } = await does(commands.createProject, { name });
  const items = lots(count);
  const { id } = await does(commands.createEstimate, { project, items: items.slice(0, 40) });
  for (let at = 40; at < count; at += 40) await does(commands.addItems, { estimate: id, items: items.slice(at, at + 40) });
  await does(commands.sendEstimate, { estimate: id });
}

const clinics = {};
for (const width of WIDTHS) {
  clinics[width] = (await does(commands.createProject, { name: nameOf('Clinic', width), customer: { LastName: nameOf('Dela Pena', width) } })).id;
  await addLong(nameOf('Tower', width), 160);
}
const worker = `Nestor ${stamp}`;
await does(commands.addWorker, { name: worker, dayRate: 700 });

const openProject = ({ go, main }, name) => go('#construction-projects').then(() => main.getByText(name).first().click());

await check('live-engineer', 'a Site engineer prices the work on a real server', async (at) => {
  const { go, button, box, sees, keep, page, dialog, main, closed, pick, width } = at;
  await openProject(at, nameOf('Clinic', width));
  await button('Make the quotation').click();
  for (const label of ['Indirect cost', 'Contingency', 'Profit']) await box(label).fill('0');
  await button('Add the work items', dialog).click();
  await closed();
  await button('Add work items').click();
  if (await dialog.getByRole('radio', { name: 'Write it here' }).count()) await dialog.getByRole('radio', { name: 'Write it here' }).check();
  await box('Subcontractor').fill('10000');
  await box('Work, as the client reads it').fill('Partition wall');
  await box('How much').fill('2');
  await box('Unit', dialog).fill('lot');
  await pick('Part of the work', 'Masonry', dialog);
  await button('Add the work item', dialog).click();
  await page.getByText('Partition wall is added').first().waitFor();
  await button('Done', dialog).click();
  await closed();
  await sees('22,400.00');
  // Giving it to the client is for the owner and the supervisor.
  assert.equal(await main.getByRole('button', { name: 'Give it to the client' }).count(), 0);
  await keep('quotation');
  await openProject(at, nameOf('Tower', width));
  await page.getByRole('tab', { name: /Quotations/ }).click();
  await main.getByText('Quotation, version 1').first().click();
  await button('Make a new version').click();
  await main.getByRole('heading', { name: 'Quotation, version 2' }).waitFor();
  await keep('copying');
  await page.getByText('All 160 work items are in').first().waitFor({ timeout: 600_000 });
  await sees('16,000.00');
  await go('#construction-unit-costs');
  await main.getByRole('heading', { level: 1 }).waitFor();
}, { server: person(SUITE_ENGINEER) });

for (const width of WIDTHS) {
  const [estimate] = await owner.list('estimate', { where: { Project: clinics[width] } });
  await does(commands.sendEstimate, { estimate: estimate.id });
  await does(commands.acceptEstimate, { estimate: estimate.id, retentionRate: 0.1 });
}

await check('live-costs', 'a Site engineer posts materials and labour on a real server', async (at) => {
  const { button, box, sees, keep, page, main, width, go } = at;
  await openProject(at, nameOf('Clinic', width));
  await button('Post costs').click();
  await box('What').fill('Hollow blocks');
  await box('Quantity').fill('100');
  await box('Price of one').fill('15');
  await box('Bought from').click();
  await box('Bought from').fill(nameOf('Hardware', width));
  await page.getByRole('option', { name: /Add new supplier/ }).click();
  await button('Save the supplier', at.dialog).click();
  await at.closed();
  await button('Post the cost').click();
  await page.getByText(/Hollow blocks posted/).first().waitFor();
  await page.getByRole('radio', { name: 'Labour' }).check();
  // Both widths share the worker, so the two halves of the day are posted at about the same moment.
  await box(`Days of ${worker}`).fill('0.5');
  await button(/^Post PHP/).click();
  await page.getByText(/^1 worker posted/).first().waitFor();
  await keep('costs');
  await openProject(at, nameOf('Clinic', width));
  await page.getByRole('tab', { name: 'Budget' }).click();
  await sees('Partition wall');
  assert.equal(await page.getByRole('link', { name: 'Books' }).count(), 0);
  await go('#books-journal');
  assert.equal(await main.getByRole('button', { name: 'Write an entry' }).count(), 0);
}, { server: person(SUITE_ENGINEER) });

await check('live-keeper', 'a Bookkeeper bills, collects, posts the day and reads the books on a real server', async (at) => {
  const { button, box, sees, keep, page, dialog, main, closed, width, go, pick, text, because } = at;
  await openProject(at, nameOf('Clinic', width));
  await button('Bill the work done', main).click();
  await box('Percent done, Partition wall').fill('50');
  await button('Check the amounts').click();
  await sees('The client pays now');
  await button('Save the billing').click();
  await sees('The billing is saved');
  await go('#books-receivables');
  await main.getByText(nameOf('Dela Pena', width)).first().click();
  await sees('Not paid yet');
  // 11,200.00 of work less a tenth held back.
  await sees('10,080.00');
  await button('Receive a payment').click();
  await box('Amount to pay').fill('5000');
  await dialog.getByRole('radio', { name: 'Cash', exact: true }).check();
  await button('Save the payment of PHP 5,000.00').click();
  await closed();
  await page.getByText(/PHP 5,000\.00 received from/).first().waitFor();
  await keep('account');
  await go('#books-voucher');
  await box('Paid to').fill(nameOf('Rey Hardware', width));
  await box('What for').fill('Nails');
  await pick('Kind of cost', '6050 Supplies');
  await box('Amount').fill('150');
  await button('Pay PHP 150.00').click();
  await sees(nameOf('Rey Hardware', width), dialog);
  await button('Void it').click();
  await because('Written twice');
  await button('Void the voucher').click();
  await sees('This voucher is void', dialog);
  await page.keyboard.press('Escape');
  await closed();
  await go('#books-entry');
  await sees('Write a journal entry');
  await box('Date').fill(addDays(today(), -1));
  await box('What it is for').fill(nameOf('Bank interest', width));
  await pick('Account, line 1', 'Cash in bank');
  await box('Debit').fill('10');
  await pick('Account, line 2', 'Bank and card charges');
  await button(/on line 2/).click();
  await button('Save the entry').click();
  await page.getByText(/^Entry saved: /).first().waitFor();
  await go('#books-post');
  await button('Post the day', main).click();
  await sees('Nothing new to post');
  await go('#books-months');
  await main.getByRole('heading', { level: 1 }).waitFor();
  await keep('months');
  await go('#books-accounts');
  await sees('Cash on hand');
  assert.match(await text(), /1010/);
}, { server: person(SUITE_KEEPER) });
