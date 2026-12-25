// The money of a job on the screens: terms that need a word, money given back after work was taken off, a closed job opened again, and a cost that needs approval.
// Run: node tests/browser/construction-money.spec.mjs
import assert from 'node:assert/strict';
import { check, sampleWith } from './construction-browser.mjs';

/** 224,000 with half in advance. Work for 112,000 is billed and all is paid; then 80 x 1,120 = 89,600 is taken off, so 22,400 is too much. */
const SHRUNK = sampleWith(`
  const step = (contentType, data) => ({ op: 'create', contentType, id: newId(), data });
  await store.batch([step('staff', { Name: 'Owner', Position: 'Owner', UserId: users.find((user) => user.role === 'Owner').id }), step('staff', { Name: 'Site', Position: 'Site engineer', UserId: users.find((user) => user.role === 'Site engineer').id }),
    step('taxSetting', { EffectiveFrom: '2020-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' })], { key: newId() });
  await run(books.setUpChart, {});
  const { id: project } = await run(commands.createProject, { name: 'Sample house' });
  const sign = async (kind, items, terms = {}) => {
    const made = await run(commands.createEstimate, { project, kind, items });
    await run(commands.sendEstimate, { estimate: made.id });
    await run(commands.acceptEstimate, { estimate: made.id, ...terms });
    return made.items;
  };
  const [fill, wall] = await sign('Contract', [{ itemNo: 'A', division: 'Site works', description: 'Fill', unit: 'cu m', qty: 100, material: 1000 }, { itemNo: 'B', division: 'Masonry', description: 'Wall', unit: 'sq m', qty: 50, material: 2000 }], { retentionRate: 0.1, advanceRate: 0.5 });
  await run(commands.billAdvance, { project });
  await run(commands.billProgress, { project, percents: [{ item: fill, percent: 100 }] });
  await run(commands.collect, { project, amount: 156800, method: 'BankTransfer' });
  const [less] = await sign('Variation', [{ itemNo: 'C', division: 'Site works', description: 'Less fill', unit: 'cu m', qty: -80, material: 1000 }]);
  await run(commands.billProgress, { project, percents: [{ item: wall, percent: 100 }, { item: less, percent: 100 }] });
  const { id: next } = await run(commands.createProject, { name: 'Next house' });
  const { id: quoted } = await run(commands.createEstimate, { project: next, items: [{ itemNo: 'A', division: 'Site works', description: 'Fill', unit: 'cu m', qty: 200, material: 1000 }] });
  await run(commands.sendEstimate, { estimate: quoted });
`);

await check('construction-give-back', 'what the client paid too much is given back, and the project is closed and opened again', async (at) => {
  const { button, box, sees, keep, main, dialog, closed, page, because, figure } = at;
  await main.getByText('Sample house').first().click();
  // After the last billing 35,840 of the advance is open and 13,440 of retention is held: 22,400 is too much.
  await sees('The client was billed PHP 22,400.00 too much');
  assert.equal(await figure('To give back to the client'), '22,400.00');
  await keep('too-much');
  await button('Work is finished').click();
  await button('The work is finished', dialog).click();
  await closed();
  await button('Release the retention').click();
  await sees(/PHP 13,440\.00 of it takes back what is left of the advance, so the client is billed PHP 0\.00/, dialog);
  await keep('release');
  await button('Bill PHP 0.00', dialog).click();
  await closed();
  await button('Give money back').click();
  await sees('Paid out', dialog);
  await keep('give-back');
  await button('Pay out PHP 22,400.00', dialog).click();
  await closed();
  await page.getByRole('tab', { name: /Billings/ }).click();
  await main.getByText(/Money given back to the client, Bank transfer/).first().click();
  await keep('given-back');
  await page.keyboard.press('Escape');
  await closed();
  await button('Close the project').click();
  await button('Close the project', dialog).click();
  await closed();
  await button('Open it again').click();
  await because('A bill came late');
  await button('Open it again', dialog).click();
  await closed();
  await button('Close the project').waitFor();
}, { business: 'sample', extra: SHRUNK });

await check('construction-terms', 'an advance that the billings do not take back evenly is said while it is typed', async (at) => {
  const { button, box, sees, keep, main, dialog, page } = at;
  await main.getByText('Next house').first().click();
  await button('Open the quotation').click();
  await button('The client accepts').click();
  await box('Advance payment').fill('15');
  assert.equal(await dialog.getByText('The advance is not taken back evenly').count(), 0);
  // 95% of 224,000 is 212,800; after a retention of 22,400 the billings hold 201,600.
  await box('Advance payment').fill('95');
  await sees('The advance is not taken back evenly', dialog);
  await sees(/at least 11200\.00 comes off the retention/, dialog);
  await keep('terms');
  await page.keyboard.press('Escape');
}, { business: 'sample', extra: SHRUNK });

await check('construction-approval', 'cash above the limit asks for an approval and keeps what was typed', async (at) => {
  const { box, button, sees, keep, page, dialog, main } = at;
  await main.getByText('Sample house').first().waitFor();
  await at.go('#construction-costs');
  await box('Project').click();
  await page.getByRole('option', { name: /Sample house/ }).first().click();
  await box('What').fill('Gravel');
  await box('Price of one').fill('2500');
  await box('Paid from').selectOption({ label: 'Cash' });
  await sees(/Above PHP 1,000\.00 in a day/);
  await keep('large');
  await button('Post the cost').click();
  await sees(/Above PHP 1,000\.00 in a day/, dialog);
  await box('Why?', dialog).fill('Paid at the gate');
  await box('Approved by', dialog).selectOption({ label: 'Owner' });
  await keep('approve');
  await button('Approve and post', dialog).click();
  await page.getByText('Gravel posted, PHP 2,500.00').waitFor();
}, { role: 'Site engineer', business: 'sample', extra: SHRUNK });

await check('construction-not-here', 'a project, a quotation, a billing and a unit cost that are not there say so, with a way back', async (at) => {
  const { go, button, sees, main, keep } = at;
  await go('#construction-unit-cost--00000000-0000-4000-8000-0000000000aa');
  await sees('This unit cost is not here');
  await keep('unit-cost');
  await button('All unit costs').click();
  await main.getByRole('heading', { level: 1, name: 'Unit costs' }).waitFor();
  for (const [page, what] of [['construction-project', 'project'], ['construction-estimate', 'quotation'], ['construction-bill', 'project']]) {
    await go(`#${page}--00000000-0000-4000-8000-0000000000aa`);
    await sees(`This ${what} is not here`);
    await main.getByRole('button', { name: 'All projects', exact: true }).click();
    await main.getByRole('heading', { level: 1, name: 'Projects' }).waitFor();
  }
}, { business: 'sample', extra: SHRUNK });

await check('construction-wrong-year', 'a contract and a billing dated 2062 are stopped at the date box', async (at) => {
  const { button, box, sees, dialog, keep, main, page } = at;
  await main.getByText('Next house').first().click();
  await button('Open the quotation').click();
  await button('The client accepts').click();
  await box('Contract signed on').fill('2062-07-06');
  await sees(/or earlier/, dialog);
  await button('Sign the contract', dialog).click();
  await page.waitForTimeout(300);
  assert.equal(await dialog.count(), 1);
  await box('Contract signed on').fill(await page.evaluate(() => new Date(Date.now() + 8 * 3600e3).toISOString().slice(0, 10)));
  await button('Sign the contract', dialog).click();
  await at.closed();
  await button('Bill the work done', main).click();
  await button('Everything is finished').click();
  await button('Check the amounts').click();
  await box('Date').fill('2062-07-06');
  await sees(/or earlier/);
  await button('Save the billing').click();
  await page.waitForTimeout(300);
  assert.equal(await main.getByText('The billing is saved').count(), 0);
  await keep('year');
}, { business: 'sample', extra: SHRUNK });

/** 224,000 with 15% in advance, 33,600, all paid. 40 of 100 cu m of fill are billed. */
const SIGNED = sampleWith(`
  const step = (contentType, data) => ({ op: 'create', contentType, id: newId(), data });
  await store.batch([step('staff', { Name: 'Owner', Position: 'Owner', UserId: users.find((user) => user.role === 'Owner').id }),
    step('taxSetting', { EffectiveFrom: '2020-01-01', VatRegistered: true, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' })], { key: newId() });
  await run(books.setUpChart, {});
  const { id: project } = await run(commands.createProject, { name: 'Sample house' });
  const made = await run(commands.createEstimate, { project, vatRate: 0.12, items: [{ itemNo: 'A', division: 'Site works', description: 'Fill', unit: 'cu m', qty: 100, material: 1000 }, { itemNo: 'B', division: 'Masonry', description: 'Wall', unit: 'sq m', qty: 50, material: 2000 }] });
  await run(commands.sendEstimate, { estimate: made.id });
  await run(commands.acceptEstimate, { estimate: made.id, retentionRate: 0.1, advanceRate: 0.15 });
  await run(commands.billAdvance, { project });
  await run(commands.billProgress, { project, percents: [{ item: made.items[0], percent: 40 }] });
  await run(commands.collect, { project, amount: 67200, method: 'BankTransfer' });
`);

await check('construction-less-work', 'a variation order takes work off the contract, down to the work not billed yet', async (at) => {
  const { button, box, sees, keep, page, dialog, main, closed, pick, figure } = at;
  const variation = async (title, qty) => {
    await page.getByRole('tab', { name: /Quotations/ }).click();
    await button('New variation order').click();
    await box('Title').fill(title);
    await button('Add the work items', dialog).click();
    await closed();
    await button('Add work items').click();
    await box('Materials').fill('1000');
    await box('Work, as the client reads it').fill('Fill that is not needed');
    await box('How much').fill(qty);
    await box('Unit').fill('cu m');
    await pick('Part of the work', 'Site works', dialog);
    await keep(`item${qty}`);
    await button('Add the work item', dialog).click();
    await page.getByText('Fill that is not needed is added').first().waitFor();
    await button('Done', dialog).click();
    await closed();
    await button('Give it to the client').click();
    await button('It goes to the client', dialog).click();
    await closed();
    await button('The client accepts').click();
  };
  await main.getByText('Sample house').first().click();
  // 44,800 is billed of 224,000, so 179,200 is left: 160 cu m of 1,120. One more cannot be taken off.
  await variation('Too much off', '-161');
  await dialog.getByRole('button', { name: /accept|contract/i }).last().click();
  await sees(/below the 44800\.00 already billed/, dialog);
  await keep('too-much-off');
  await page.keyboard.press('Escape');
  await closed();
  await button('Go to the project').click();
  await variation('Less fill', '-50');
  await dialog.getByRole('button', { name: /accept|contract/i }).last().click();
  await closed();
  // 50 x 1,120 = 56,000 off: 168,000 is left, 44,800 of it billed.
  await page.getByRole('tab', { name: 'Overview' }).click();
  assert.equal(await figure('Contract with variation orders'), '168,000.00');
  await keep('less');
  await button('Bill the work done', main).click();
  await button('Everything is finished').click();
  await sees('PHP 123,200.00');
  await button('Check the amounts').click();
  // 10% of 123,200 is kept, 12,320. Of the advance 33,600 less 6,720 is left, 26,880, and the last billing takes all of it: 84,000 to pay.
  await sees('12,320.00');
  await sees('26,880.00');
  await sees('84,000.00');
  await keep('last-billing');
  await button('Save the billing').click();
  await main.getByText('The billing is saved').first().waitFor();
}, { business: 'sample', extra: SIGNED });
