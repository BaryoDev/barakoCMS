// The owner sets the hotel up: every Setup screen is opened, and an entry of each kind is added or changed. On the demo hotel.
import assert from 'node:assert/strict';
import { check } from './hotel-browser.mjs';

await check('setup', 'Setting up the hotel', async (h) => {
  const { go, box, button, sees, dialog, keep, closed, text, main, page } = h;
  const open = async (screen, title) => { await go(`#setup-${screen}`); await main.getByRole('heading', { level: 1, name: title }).waitFor({ timeout: 40000 }); };
  const save = async () => { await button('Save', dialog).click(); await closed(); };

  await open('business', 'Business');
  await box('Phone').fill('038 555 0199');
  await button('Save the details').click();
  await page.getByText('Business details saved').waitFor();
  await keep('business');

  await open('rooms', 'Rooms');
  await button('Add a room').click();
  await box('Room number or name', dialog).fill('101');
  await box('Type', dialog).selectOption({ label: 'Deluxe' });
  await button('Save', dialog).click();
  await sees('Another room has this number.', dialog);
  await box('Room number or name', dialog).fill('206');
  await box('Floor', dialog).fill('Floor 2');
  await keep('room');
  await save();
  await button('Change 206').click();
  assert.equal(await box('Floor', dialog).inputValue(), 'Floor 2');
  await dialog.getByLabel('This room is in use').uncheck();
  await save();
  await sees('Not in use');

  await open('rates', 'Room prices');
  await button('Change Deluxe, Normal price').click();
  await box('Room only', dialog).fill('2500');
  await keep('rate');
  await save();
  await sees('2,500.00');
  await button('Change Deluxe, Long stay').click();
  await dialog.getByLabel('Use this price first').check();
  await sees('Normal price was used first until now', dialog);
  await keep('mark-moves');
  await save();
  const first = async (name) => (await main.getByRole('row', { name: new RegExp(`Deluxe, ${name}`) }).innerText()).includes('Yes');
  assert.equal(await first('Long stay'), true, 'The price marked last is used first.');
  assert.equal(await first('Normal price'), false, 'The mark has left the other price by itself.');
  await button('Change Deluxe, Long stay').click();
  await dialog.getByLabel('Use this price first').uncheck();
  await sees('No price is used first for Deluxe', dialog);
  await save();
  await sees('No price is used first: Deluxe');
  await keep('no-first-price');
  await button('Change Deluxe, Normal price').click();
  await dialog.getByLabel('Use this price first').check();
  await save();
  await main.getByText('No price is used first: Deluxe').waitFor({ state: 'detached' });

  await open('rooms', 'Rooms');
  await page.getByRole('tab', { name: 'Types of room' }).click();
  await button('Add a type of room').click();
  await box('Name', dialog).fill('Garden hall');
  await dialog.getByRole('radio', { name: 'Functions' }).check();
  await save();
  await sees('No price yet: Garden hall');
  await keep('type-without-price');

  await open('packages', 'Packages');
  await button('Add a package').click();
  await box('Name', dialog).fill('Wedding');
  await box('Price', dialog).fill('60000');
  await save();
  await sees('60,000.00');

  await open('agents', 'Agents');
  await button('Add an agent').click();
  await box('Name', dialog).fill('Blue Coast Travel');
  await box('Percent of the whole bill', dialog).fill('8');
  await save();
  await sees('Blue Coast Travel');

  await open('staff', 'Staff');
  await button('Add a person').click();
  await box('Name', dialog).fill('Ana Belmonte');
  await save();
  await sees('Ana Belmonte');

  await open('pay-methods', 'Ways to pay');
  await button('Add a way to pay').click();
  await box('Name', dialog).fill('Second bank');
  await box('Counts as', dialog).selectOption({ label: 'Bank transfer' });
  await save();
  await sees('Second bank');

  await open('tax', 'Tax and discounts');
  await sees('An accountant has not confirmed these rates');
  await button('Change 1 Jan 2024').click();
  await sees('These rates already count', dialog);
  assert.equal(await box('VAT', dialog).isDisabled(), true);
  await box('Confirmed by', dialog).fill('R. Salonga, CPA');
  await keep('tax');
  await save();
  await sees('Confirmed by R. Salonga, CPA');
  assert.doesNotMatch(await text(), /not confirmed/i);
}, { role: 'Owner', demo: true });

await check('items', 'Items, their units and a file of items', async (h) => {
  const { go, box, button, sees, dialog, keep, closed, main, page } = h;
  await go('#setup-items');
  await button('Add an item').waitFor({ timeout: 40000 });
  await button('Add an item').click();
  await box('Name', dialog).fill('Cola in a can');
  await box('Code', dialog).fill('COLA');
  await box('Cost', dialog).fill('20');
  await box('Mark-up', dialog).fill('40');
  assert.equal(await box('Price', dialog).inputValue(), '28.00');
  await box('Price', dialog).fill('33.60');
  assert.equal(await box('Mark-up', dialog).inputValue(), '68');
  // 33.60 / 1.12 = 30.00, less 20.00 / 1.12 = 17.86, because the cost has VAT in it too.
  await sees('Each piece earns PHP 12.14 after VAT, 40.5% of the price without VAT.', dialog);
  await button('Add a unit', dialog).click();
  await box('Unit 1', dialog).fill('box');
  await button('Save', dialog).click();
  await sees('Other unit 1 needs a name, and how much it contains.', dialog);
  await box('Unit 1 contains', dialog).fill('24');
  await keep('item');
  await button('Save', dialog).click();
  await closed();
  await button('Change Cola in a can').click();
  assert.equal(await box('Unit 1 contains', dialog).inputValue(), '24');
  await box('Price', dialog).fill('35');
  await dialog.getByRole('radio', { name: 'Exempt' }).check();
  await button('Save', dialog).click();
  await closed();
  await button('Change Cola in a can').click();
  assert.equal(await dialog.getByRole('radio', { name: 'Exempt' }).isChecked(), true);
  await button('Cancel', dialog).click();

  await button('Load from a file').click();
  const file = 'Code,Item,Category,Unit,Cost,Price\r\nCOLA,Cola in a can,,piece,21,35\r\nSOAP,"Soap, small",Guest services,piece,8,15\r\nSOAP,Soap again,,piece,8,15\r\nX1,No such,Nowhere,piece,1,2\r\n';
  await dialog.locator('input[type=file]').setInputFiles({ name: 'items.csv', mimeType: 'text/csv', buffer: Buffer.from(file) });
  await sees('1 new, 1 changed, 0 the same, 2 refused', dialog);
  await keep('file');
  await button('Load 2 items', dialog).click();
  await closed();
  await sees('Soap, small');
  await sees('21.00');
  await keep('items');
  const saving = page.waitForEvent('download');
  await button('Save as spreadsheet').click();
  assert.match((await saving).suggestedFilename(), /^item-list\.csv$/);
  await button('Print').click();
  await sees('Not an official receipt', dialog);
  await keep('item-list');
  await button('Close', dialog).click();
  await main.getByRole('tab', { name: 'Categories' }).click();
  await button('Add a category').click();
  await box('Name', dialog).fill('Drinks');
  await button('Save', dialog).click();
  await closed();
  await sees('Drinks');
}, { role: 'Owner', demo: true });
