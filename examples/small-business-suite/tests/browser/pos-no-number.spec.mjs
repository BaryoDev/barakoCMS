// Runs with plain node: node tests/browser/pos-no-number.spec.mjs [part of a name]
// Only the server gives numbers. This walks the till while nothing has one yet, the way it is after hours without internet, and reads every page and dialog.
import assert from 'node:assert/strict';
import { check } from './pos-browser.mjs';

const wanted = process.argv[2] ?? '';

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
      pages += 1;
      const said = await page.evaluate(() => [...document.querySelectorAll('body *')].flatMap((node) => [node.getAttribute('aria-label'), ...[...node.childNodes].filter((n) => n.nodeType === 3 && node.tagName !== 'SCRIPT' && node.tagName !== 'STYLE').map((n) => n.data)]).filter((text) => /undefined|\bnull\b|NaN/.test(text ?? '')));
      wrong.push(...said.map((text) => `${place}: ${text.trim()}`));
    },
    finish(atLeast) { assert.ok(pages >= atLeast, `only ${pages} places were read`); assert.deepEqual([...new Set(wrong)], []); },
  };
}

async function sellOne({ page, main, dialog, scan, button, box, closed }) {
  await scan('RIC-01');
  await main.getByRole('list', { name: 'Items in this sale' }).waitFor();
  await page.keyboard.press('F9');
  await box('Cash received', dialog).fill('1000');
  await page.keyboard.press('Enter');
  await closed();
  await button('Open this sale').waitFor();
}

if ('sale'.includes(wanted)) {
  await check('no-number-sale', 'a sale without a number is sold, printed, returned and voided in words', async (at) => {
    const { page, dialog, keep, button, box, go, sees, closed } = at;
    await noNumbers(page);
    const { read, finish } = reader(page);
    await sellOne(at);
    await read('sold');
    await button('Open this sale').click();
    await sees('What was sold');
    await read('sale');
    await sees('New sale, number follows');
    await keep('sale');
    await button('Print a copy').click();
    await page.locator('[data-print="sale-slip"]').waitFor();
    await read('slip');
    await page.keyboard.press('Escape');
    await closed();
    await button('Void').click();
    await box('Why?', dialog).or(dialog.getByRole('textbox')).first().waitFor();
    await read('void');
    await keep('void');
    await page.keyboard.press('Escape');
    await closed();
    await button('Take goods back').click();
    await box(/^Come back: /, dialog).fill('1');
    await read('return');
    await box('Why does it come back?', dialog).fill('Wet sack');
    await box('Approved by', dialog).selectOption({ index: 1 });
    await button(/^Give back/, dialog).click();
    await closed();
    await sees(/Goods back from/);
    await read('returned');
    await sees('New return, number follows');
    await button('Open the sale').click();
    await sees('Goods that came back');
    await read('sale with a return');
    for (const [place, seen] of [['pos-sales', 'Sales'], ['pos-accounts', 'Customer accounts'], ['pos-layaways', 'Layaways']]) {
      await go(`#${place}`);
      await sees(seen);
      await read(place);
    }
    finish(10);
  });
}

if ('void'.includes(wanted)) {
  await check('no-number-void', 'a sale without a number is voided, and its slip says so in words', async (at) => {
    const { page, dialog, keep, button, go, sees, closed, signAs, main } = at;
    await sellOne(at);
    await signAs('Owner');
    await noNumbers(page);
    const { read, finish } = reader(page);
    await go('#pos-sales');
    await sees('Sales');
    await main.getByRole('row').nth(1).getByRole('button').or(main.getByRole('listitem').getByRole('button')).first().click();
    await sees('What was sold');
    await button('Void').click();
    await read('void');
    await dialog.getByRole('textbox').first().fill('Entered twice');
    await button('Void the sale', dialog).click();
    await page.locator('[data-print="void-slip"]').waitFor();
    await read('void slip');
    await keep('void-slip');
    await page.keyboard.press('Escape');
    await closed();
    await read('voided');
    finish(3);
  });
}

if ('shift'.includes(wanted)) {
  await check('no-number-shift', 'a shift without a number is read, counted, closed and printed in words', async (at) => {
    const { page, main, dialog, keep, button, box, go, sees, closed } = at;
    await noNumbers(page);
    const { read, finish } = reader(page);
    await go('#pos-shift');
    await sees('Cash that should be there');
    await sees('New shift, number follows');
    await read('shift');
    await button(/^Count and close/).click();
    await box('Pieces of 1000', main).fill('3');
    await main.getByRole('heading', { name: 'Close the new shift' }).waitFor();
    for (const field of ['Card slips', 'E-wallet and bank transfers', 'Cheques']) if (await main.getByLabel(field).count()) await main.getByLabel(field).fill('0');
    await main.getByLabel(/^Note/).fill('Counted for a check');
    await read('count');
    await keep('count');
    await button('Close the shift', main).click();
    await sees('Counted for a check');
    await read('closed');
    await button('Print the shift report').click();
    await read('paper');
    await button('Small roll', dialog).click();
    await page.locator('[data-print="shift-report"]').waitFor();
    await read('print');
    await page.keyboard.press('Escape');
    await closed();
    await button('Open a new shift', main).click();
    await sees('Open a shift');
    await read('open');
    await box('Pieces of 1000', main).fill('1');
    await read('open, counted');
    await go('#reports-till-day');
    await sees('Your sales');
    await read('day');
    finish(7);
  });
}

if ('reports'.includes(wanted)) {
  await check('no-number-reports', 'the reports of the till name what has no number yet in words', async ({ page, main, keep, go, sees }) => {
    await noNumbers(page);
    const { read, finish } = reader(page);
    for (const [report, seen] of [['till-shifts', 'Open one to see its report. Tick several to add them up.'], ['till-day', 'How the sales were paid'], ['till-sales', 'By item']]) {
      await go(`#reports-${report}`);
      await sees(seen);
      if (report === 'till-shifts') {
        await main.getByRole('checkbox').first().check();
        await sees('Number follows');
      }
      await read(report);
      await keep(report);
    }
    finish(3);
  }, { role: 'Owner' });
}
