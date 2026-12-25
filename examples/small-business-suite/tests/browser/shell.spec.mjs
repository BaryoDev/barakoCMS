// Runs with plain node: node tests/browser/shell.spec.mjs
// Playwright is taken from the global npm folder, or from PLAYWRIGHT_ROOT. SHOTS=<folder> keeps a picture of every size and theme.
// OVERLAY=<folder> is searched before web/, for trying the shell with stand-in files.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { serve, WEB } from './server.mjs';

const root = process.env.PLAYWRIGHT_ROOT ?? execFileSync('npm', ['root', '-g'], { encoding: 'utf8' }).trim();
const { chromium } = createRequire(`${root}/`)('playwright');
const roots = [process.env.OVERLAY, WEB].filter(Boolean);
const browser = await chromium.launch();
// The product has no page with every piece of the kit, so it is put on the menu of this site only.
const gallery = {
  '/shell/gallery.mjs': readFileSync(new URL('./gallery.mjs', import.meta.url), 'utf8'),
  '/shell/setup-part.mjs': `${readFileSync(new URL('../../web/shell/setup-part.mjs', import.meta.url), 'utf8')}
import { Gallery } from './gallery.mjs';
registerPart({ id: 'setup', screens: [{ id: 'gallery', title: 'Building blocks', roles: ['Owner'], component: Gallery, order: 99 }] });`,
};
const site = await serve({ roots, extra: gallery });
const checks = [];
// A part that is not written yet is a missing file. The shell carries on and shows it under This device.
const NOT_INSTALLED = /\/parts\/[a-z]+\/index\.mjs$/;
const check = (name, fn) => checks.push({ name, fn });

async function open(hash = '#setup-gallery', { url = site.url, ...options } = {}) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 800 }, ...options });
  const page = await context.newPage();
  page.problems = [];
  // The browser reports a part that is not installed yet as a failed request. The shell shows it in Setup, so it is not a fault here.
  page.on('console', (m) => { if (m.type() === 'error' && !/404|Failed to load resource/.test(m.text())) page.problems.push(m.text()); });
  page.on('pageerror', (e) => page.problems.push(e.message));
  await page.goto(`${url}/index.html${hash}`);
  await page.locator('h1').first().waitFor();
  return page;
}
const done = async (page) => { assert.deepEqual(page.problems, []); await page.context().close(); };
const button = (page, name) => page.getByRole('button', { name, exact: true });
const focused = (page) => page.evaluate(() => document.activeElement?.getAttribute('aria-label') ?? document.activeElement?.textContent);

/** Every piece of text on the page against the colour behind it. Runs in the browser. */
function lowContrast() {
  const parse = (c) => { const n = c.match(/[\d.]+/g).map(Number); return { r: n[0], g: n[1], b: n[2], a: n[3] ?? 1 }; };
  const mix = (top, under) => ({ r: top.r * top.a + under.r * (1 - top.a), g: top.g * top.a + under.g * (1 - top.a), b: top.b * top.a + under.b * (1 - top.a), a: 1 });
  const light = ({ r, g, b }) => [r, g, b].map((v) => v / 255).map((v) => (v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4)).reduce((t, v, i) => t + v * [0.2126, 0.7152, 0.0722][i], 0);
  const behind = (el) => {
    const layers = [];
    for (let at = el; at; at = at.parentElement) { const c = parse(getComputedStyle(at).backgroundColor); if (c.a > 0) { layers.push(c); if (c.a === 1) break; } }
    return layers.reverse().reduce((under, top) => mix(top, under), { r: 255, g: 255, b: 255, a: 1 });
  };
  const seen = [];
  const bad = [];
  const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  while (walk.nextNode()) {
    const el = walk.currentNode.parentElement;
    if (!walk.currentNode.textContent.trim() || !el.checkVisibility() || el.closest('.unseen, .skip, option')) continue;
    const back = behind(el);
    const [a, b] = [light(mix(parse(getComputedStyle(el).color), back)), light(back)].sort((x, y) => y - x);
    seen.push(el);
    if ((a + 0.05) / (b + 0.05) < 4.5) bad.push(`${el.className || el.tagName}: "${walk.currentNode.textContent.trim().slice(0, 30)}" ${((a + 0.05) / (b + 0.05)).toFixed(2)}`);
  }
  return { count: seen.length, bad: [...new Set(bad)] };
}

const tooWide = (page) => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);

for (const width of [360, 768, 1280]) {
  for (const colorScheme of ['light', 'dark']) {
    check(`${width}px ${colorScheme}: every screen fits, text is readable, targets are large`, async () => {
      const page = await open('#setup-gallery', { viewport: { width, height: 800 }, colorScheme });
      if (process.env.SHOTS) await page.screenshot({ path: `${process.env.SHOTS}/gallery-${width}-${colorScheme}.png`, fullPage: true });
      for (const tab of ['Short', 'Long', 'Ledger', 'Cut off', 'Empty']) {
        await page.getByRole('tab', { name: tab }).click();
        assert.equal(await tooWide(page), 0, `the ${tab} list makes the page scroll sideways`);
        const contrast = await page.evaluate(lowContrast);
        assert.ok(contrast.count > 100);
        assert.deepEqual(contrast.bad, []);
      }
      const small = await page.evaluate(() => [...document.querySelectorAll('.button, .parts a, .choice-one, .tab-list button, select, input:not([type=checkbox], [type=radio])')]
        .filter((el) => el.checkVisibility()).map((el) => ({ h: el.getBoundingClientRect().height, t: el.outerHTML.slice(0, 80) })).filter((x) => x.h < 40 && x.h > 0));
      assert.deepEqual(small, []);
      const routes = await page.evaluate(async () => (await import('./shell/registry.mjs')).visibleParts('Owner').flatMap((p) => p.screens.map((s) => s.route)));
      assert.ok(routes.length >= 2);
      for (const route of routes) {
        await page.evaluate((r) => { location.hash = r; }, route);
        await page.waitForTimeout(150);
        assert.equal(await tooWide(page), 0, `${route} scrolls sideways`);
        assert.equal(await page.getByText('This screen stopped working').count(), 0, `${route} stopped working`);
        assert.deepEqual((await page.evaluate(lowContrast)).bad, [], route);
        if (process.env.SHOTS) await page.screenshot({ path: `${process.env.SHOTS}/${route}-${width}-${colorScheme}.png` });
      }
      await done(page);
    });
  }
}

check('A reason typed in the moment the question appears is kept', async () => {
  const page = await open();
  await button(page, 'Void charge').waitFor();
  const typed = await page.evaluate(async () => {
    const shown = new Promise((resolve) => { new MutationObserver((_, watch) => { const box = document.querySelector('dialog[open] input'); if (box) { watch.disconnect(); resolve(box); } }).observe(document.body, { childList: true, subtree: true, attributes: true }); });
    [...document.querySelectorAll('button')].find((one) => one.textContent === 'Void charge').click();
    const box = await shown;
    box.value = 'Wrong room';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    await new Promise((resolve) => { setTimeout(resolve, 300); });
    return box.value;
  });
  assert.equal(typed, 'Wrong room');
  await button(page, 'Void charge').last().click();
  await page.getByText('Charge 000123 voided: Wrong room').first().waitFor();
  await done(page);
});

check('A reason that is being typed stays while the page behind the question changes, and is gone when it is asked again', async () => {
  const page = await open();
  await page.evaluate(async () => {
    const { ConfirmDialog } = await import('/shell/dialog.mjs');
    const { html, render } = await import('/shell/ui.mjs');
    const place = document.body.appendChild(document.createElement('div'));
    // Every call hands over new objects, as a page that redraws does.
    window.ask = (open, body) => render(html`<${ConfirmDialog} open=${open} title="Void it?" body=${body} confirmLabel="Void it" danger reason="Why is it voided?" onConfirm=${(given) => { window.given = given.reason; }} onClose=${() => {}}><p>${body}</p><//>`, place);
    window.ask(true, 'One line waits');
  });
  const box = page.getByLabel('Why is it voided?');
  await box.fill('Wrong');
  for (const body of ['Two lines wait', 'Three lines wait']) {
    await page.evaluate((text) => window.ask(true, text), body);
    await page.getByText(body).first().waitFor();
    await page.waitForTimeout(100);
    await page.keyboard.type(' room');
  }
  assert.equal(await box.inputValue(), 'Wrong room room');
  await button(page, 'Void it').click();
  assert.equal(await page.evaluate(() => window.given), 'Wrong room room');
  await page.evaluate(() => { window.ask(false, ''); });
  await box.waitFor({ state: 'detached' });
  await page.evaluate(() => { window.ask(true, 'Asked again'); });
  assert.equal(await box.inputValue(), '');
  await done(page);
});

check('Changes that come in a burst make a list read again once more, not once for each', async () => {
  const page = await open();
  const seen = await page.evaluate(async () => {
    const { html, render, useLoad } = await import('./shell/kit.mjs');
    let tell;
    let stored = 0;
    let reads = 0;
    const store = { on: (event, fn) => { tell = fn; return () => {}; } };
    const read = async () => { reads++; const value = stored; await new Promise((done) => setTimeout(done, 60)); return value; };
    const List = () => html`<p id="burst">${useLoad(read, [store]).value}</p>`;
    const place = document.body.appendChild(document.createElement('div'));
    render(html`<${List} />`, place);
    await new Promise((done) => setTimeout(done, 150));
    for (let i = 0; i < 20; i++) { stored++; tell({}); await new Promise((done) => setTimeout(done, 5)); }
    await new Promise((done) => setTimeout(done, 300));
    return { reads, shown: place.textContent };
  });
  assert.equal(seen.shown, '20');
  assert.ok(seen.reads <= 5, `the list was read ${seen.reads} times`);
  await done(page);
});

check('Every installed part opens', async () => {
  const page = await open('#setup-device');
  const failed = await page.evaluate(async () => (await import('./shell/device-screen.mjs')).failedParts);
  const broken = failed.filter((p) => existsSync(`${WEB}parts/${p.id}/index.mjs`));
  assert.deepEqual(broken, []);
  await done(page);
});

check('The theme choice wins over the device and is kept', async () => {
  const page = await open('#setup-device', { colorScheme: 'dark' });
  const ground = () => page.evaluate(() => getComputedStyle(document.body).backgroundColor);
  assert.notEqual(await ground(), 'rgb(255, 255, 255)');
  await page.getByRole('radio', { name: 'Light', exact: true }).check();
  assert.equal(await ground(), 'rgb(255, 255, 255)');
  await page.reload();
  await page.locator('h1').waitFor();
  assert.equal(await ground(), 'rgb(255, 255, 255)');
  await done(page);
});

check('The room calendar works by keyboard alone', async () => {
  const page = await open();
  const cell = (r, d) => page.locator(`[data-cell="${r}-${d}"]`);
  assert.equal(await page.locator('.time [role=gridcell][tabindex="0"]').count(), 1);
  await page.locator('.time [role=gridcell][tabindex="0"]').focus();
  await page.keyboard.press('Control+Home');
  assert.equal(await cell(0, 0).evaluate((el) => el === document.activeElement), true);
  assert.match(await focused(page), /^Room 101, Tue|^Room 101, /);
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.toast strong').innerText(), 'Maria Reyes');
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('Shift+ArrowRight');
  assert.equal(await page.locator('.time-cell.is-picked').count(), 2);
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('.time-cell.is-picked').count(), 0);
  await page.keyboard.press('Shift+ArrowLeft');
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.toast strong').innerText(), 'Room 101 is free');
  await page.keyboard.press('End');
  assert.equal(await cell(0, 13).evaluate((el) => el === document.activeElement), true);
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowDown');
  assert.equal(await cell(1, 13).evaluate((el) => el === document.activeElement), true);
  await done(page);
});

check('A mouse can drag over free days, and headers stay in sight', async () => {
  const page = await open();
  const grid = page.locator('.time');
  await grid.evaluate((el) => { el.scrollTop = 200; });
  const [box, head] = [await grid.boundingBox(), await page.locator('.time-head').boundingBox()];
  assert.ok(Math.abs(head.y - box.y) <= 2);
  await grid.evaluate((el) => { el.scrollTop = 0; });
  const free = await page.evaluate(() => {
    const cells = [...document.querySelectorAll('[data-cell]')];
    const at = cells.findIndex((c, i) => [0, 1].every((n) => cells[i + n]?.getAttribute('aria-label').endsWith('free')) && c.dataset.cell.split('-')[0] === cells[i + 1].dataset.cell.split('-')[0]);
    return [cells[at].dataset.cell, cells[at + 1].dataset.cell];
  });
  await page.locator(`[data-cell="${free[0]}"]`).hover();
  await page.mouse.down();
  await page.locator(`[data-cell="${free[1]}"]`).hover();
  await page.mouse.up();
  assert.match(await page.locator('.toast strong').innerText(), /is free$/);
  await done(page);
});

check('A dialog takes the focus, keeps it, closes on Escape and gives it back', async () => {
  const page = await open();
  await button(page, 'Say it worked').focus();
  await page.keyboard.press('F2');
  await page.locator('dialog[open]').waitFor();
  assert.equal(await page.evaluate(() => document.activeElement.tagName), 'SELECT');
  await page.keyboard.press('F2');
  assert.equal(await page.locator('dialog[open]').count(), 1);
  for (let i = 0; i < 8; i++) {
    await page.keyboard.press('Tab');
    assert.equal(await page.evaluate(() => document.activeElement === document.body || Boolean(document.activeElement.closest('dialog'))), true);
  }
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('dialog[open]').count(), 0);
  assert.match(await focused(page), /Say it worked/);
  await button(page, 'Void charge').click();
  await page.locator('dialog .is-danger').click();
  assert.equal(await page.locator('dialog .error').count(), 1);
  await page.keyboard.type('Wrong room');
  assert.equal(await page.locator('dialog input').inputValue(), 'Wrong room');
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.toast strong').innerText(), 'Charge 000123 voided: Wrong room');
  await button(page, 'Void charge').click();
  await page.keyboard.press('Escape');
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('.toast strong').innerText(), 'Nothing was voided');
  await done(page);
});

check('An error message stays, a good one is replaced, both can be closed', async () => {
  const page = await open();
  await button(page, 'Say it failed').click();
  await button(page, 'Say it worked').click();
  await button(page, 'Say it worked').click();
  assert.equal(await page.locator('.toast').count(), 2);
  await page.getByRole('button', { name: 'Close message: Your role may not do this' }).click();
  assert.equal(await page.locator('.toast').count(), 1);
  await button(page, 'Undo').click();
  assert.equal(await page.locator('.toast strong').innerText(), 'Payment 000045 taken back');
  await done(page);
});

check('Amounts can be typed naturally and are never changed under the cursor', async () => {
  const page = await open();
  const box = page.getByLabel('Amount received');
  assert.equal(await box.inputValue(), '1,250.50');
  await box.click();
  await page.keyboard.type('12345.');
  assert.equal(await box.inputValue(), '12345.');
  await page.keyboard.type('5');
  await page.keyboard.press('Tab');
  assert.equal(await box.inputValue(), '12,345.50');
  await box.fill('1,50');
  await page.keyboard.press('Tab');
  assert.equal(await box.inputValue(), '1,50');
  assert.equal(await page.getByText('Type an amount such as 1250 or 1,250.50.').count(), 1);
  const pieces = page.getByLabel('Pieces', { exact: true });
  await pieces.focus();
  await page.keyboard.press('ArrowUp');
  assert.equal(await pieces.inputValue(), '3');
  await page.getByRole('button', { name: 'Less: Pieces' }).click();
  assert.equal(await pieces.inputValue(), '2');
  await done(page);
});

check('A form points at the first problem, keeps typing over a reload, and clears after a save', async () => {
  const page = await open();
  const form = page.locator('form').first();
  await button(page, 'Save charge').click();
  assert.equal(await form.locator('.error').count(), 2);
  assert.equal(await page.evaluate(() => document.activeElement.getAttribute('role')), 'combobox');
  await page.keyboard.type('cof');
  await page.keyboard.press('Enter');
  assert.equal(await form.getByLabel('Item').inputValue(), 'Coffee, brewed');
  await form.getByLabel('Amount').fill('90');
  await form.getByLabel('Note').fill('For room 204');
  await page.reload();
  await page.locator('h1').waitFor();
  assert.equal(await form.getByLabel('Note').inputValue(), 'For room 204');
  assert.equal(await form.getByLabel('Amount').inputValue(), '90.00');
  assert.equal(await form.getByLabel('Item').inputValue(), 'Coffee, brewed');
  assert.equal(await form.getByText(/^Kept from/).count(), 1);
  await form.getByLabel('Amount').focus();
  await page.keyboard.press('Enter');
  await page.locator('.toast').waitFor();
  assert.equal(await page.locator('.toast strong').innerText(), 'Charge of PHP 90.00 saved, number 000123');
  assert.equal(await form.getByLabel('Note').inputValue(), '');
  await page.reload();
  await page.locator('h1').waitFor();
  assert.equal(await form.getByText(/^Kept from/).count(), 0);
  await done(page);
});

check('A refused save is explained and what was typed stays', async () => {
  const page = await open();
  const form = page.locator('form').nth(1);
  await form.getByLabel('Room').fill('205');
  await button(page, 'Book a taken room').click();
  await form.getByRole('alert').waitFor();
  assert.match(await form.getByRole('alert').innerText(), /already taken or changed[\s\S]*Room 204 is already held/);
  assert.equal(await form.getByLabel('Room').inputValue(), '205');
  await done(page);
});

check('Lists sort by keyboard, add up all rows, and show a page at a time', async () => {
  const page = await open();
  await page.getByRole('tab', { name: 'Short' }).focus();
  await page.keyboard.press('ArrowRight');
  assert.equal(await page.getByRole('tab', { name: 'Long' }).getAttribute('aria-selected'), 'true');
  assert.equal(await page.locator('.tab-panel tbody tr').count(), 300);
  assert.equal(await page.locator('tfoot th').innerText(), 'Total of all 650');
  await button(page, 'Later rows').click();
  await button(page, 'Later rows').click();
  assert.equal(await page.locator('.tab-panel tbody tr').count(), 50);
  assert.equal(await page.locator('.pager span').first().innerText(), 'Rows 601 to 650 of 650');
  await page.locator('thead button', { hasText: 'Bill' }).focus();
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.tab-panel tbody th').first().innerText(), 'B-000001');
  assert.equal(await page.locator('thead th').first().getAttribute('aria-sort'), 'ascending');
  await page.getByRole('tab', { name: 'Cut off' }).click();
  assert.equal(await page.locator('tfoot').count(), 0);
  await done(page);
});

check('A printed sheet always says it is not an official receipt', async () => {
  const page = await open();
  await page.evaluate(() => { window.print = () => { window.printed = document.getElementById('print-root')?.innerText; }; });
  for (const name of ['Till slip', 'A4 sheet']) {
    await button(page, name).click();
    assert.match(await page.locator('dialog .sheet').innerText(), /Not an official receipt/);
    await page.keyboard.press('Control+p');
    assert.match(await page.evaluate(() => window.printed), /Not an official receipt/);
    await page.emulateMedia({ media: 'print' });
    assert.equal(await page.locator('#app').isVisible(), false);
    assert.equal(await page.locator('#print-root .sheet').isVisible(), true);
    await page.emulateMedia({ media: 'screen' });
    await page.evaluate(() => { dispatchEvent(new Event('afterprint')); delete window.printed; });
    assert.equal(await page.locator('#print-root').count(), 0);
    await page.keyboard.press('Escape');
  }
  await done(page);
});

check('Picking over a taken day says which day is taken', async () => {
  const page = await open();
  const labels = await page.locator('[data-cell^="0-"]').evaluateAll((cells) => cells.map((c) => c.getAttribute('aria-label')));
  assert.equal(labels.length, 14);
  const isFree = (label) => label.endsWith('free');
  const last = labels.findIndex((label, i) => isFree(label) && labels[i + 1] && !isFree(labels[i + 1]));
  assert.ok(last >= 0, 'the first room needs a free day before a taken one');
  const wanted = `Room 101 is taken on ${labels[last + 1].split(', ')[1]}`;
  await page.locator(`[data-cell="0-${last}"]`).focus();
  await page.keyboard.press('Shift+ArrowRight');
  await page.keyboard.press('Enter');
  assert.equal(await page.locator('.toast strong').innerText(), wanted);
  await page.locator('.toast-close').click();
  const middle = async (day) => { const b = await page.locator(`[data-cell="0-${day}"]`).boundingBox(); return [b.x + b.width * 0.8, b.y + b.height / 2]; };
  await page.mouse.move(...await middle(last));
  await page.mouse.down();
  await page.mouse.move(...await middle(last + 1), { steps: 6 });
  await page.mouse.up();
  assert.equal(await page.locator('.toast strong').innerText(), wanted);
  await page.locator('.time-bar').first().click();
  assert.match(await page.locator('.toast strong').innerText(), /^[A-Z][a-z]+ [A-Z][a-z]+$/);
  await done(page);
});

check('On a phone a message leaves every control in reach', async () => {
  const page = await open('#setup-gallery', { viewport: { width: 360, height: 740 } });
  await page.evaluate(async () => (await import('./shell/kit.mjs')).toasts.good({ title: 'Booking BK-000123 saved', detail: 'Maria Reyes, Room 101, 24 Dec to 26 Dec. Left to pay: PHP 1,250.50.', undo: () => {} }));
  await page.locator('.toast').waitFor();
  const covered = await page.evaluate(async () => {
    const list = document.querySelector('.main > .toasts');
    const controls = [...document.querySelectorAll('.content button, .content input, .content select, .content textarea, .content a')].filter((el) => el.checkVisibility() && !el.disabled);
    const hidden = [];
    for (const el of controls) {
      el.focus();
      await new Promise(requestAnimationFrame);
      const [a, b] = [el.getBoundingClientRect(), list.getBoundingClientRect()];
      if (a.bottom > b.top + 1 && a.height < b.top) hidden.push(el.textContent || el.name || el.id);
    }
    window.scrollTo(0, document.documentElement.scrollHeight);
    await new Promise(requestAnimationFrame);
    const end = document.querySelector('.content').getBoundingClientRect().bottom <= list.getBoundingClientRect().top + 1;
    return { count: controls.length, hidden, end, bar: list.getBoundingClientRect().bottom <= document.querySelector('.rail').getBoundingClientRect().top + 1 };
  });
  assert.ok(covered.count > 30, `only ${covered.count} controls`);
  assert.deepEqual({ ...covered, count: 0 }, { count: 0, hidden: [], end: true, bar: true });
  const main = await page.evaluate(() => {
    const bar = document.createElement('div');
    bar.className = 'screen-main';
    bar.innerHTML = '<button class="button is-main">Save</button>';
    document.querySelector('.content').append(bar);
    window.scrollTo(0, 0);
    return bar.getBoundingClientRect().bottom <= document.querySelector('.main > .toasts').getBoundingClientRect().top + 1;
  });
  assert.equal(main, true);
  await done(page);
});

check('On a phone good news covers the list only until a finger moves it, and waits at the end of the page; an error stays in sight', async () => {
  const page = await open('#setup-gallery', { viewport: { width: 390, height: 740 }, hasTouch: true, isMobile: true });
  const cdp = await page.context().newCDPSession(page);
  const touch = (type, y) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: y === undefined ? [] : [{ x: 180, y }] });
  const swipe = async () => {
    const from = await page.evaluate(() => window.scrollY);
    await touch('touchStart', 420);
    for (let y = 400; y >= 200; y -= 20) await touch('touchMove', y);
    await touch('touchEnd');
    await page.waitForFunction((before) => window.scrollY > before + 50, from);
  };
  const say = (tone, title) => page.evaluate(async ([kind, words]) => (await import('./shell/kit.mjs')).toasts[kind]({ title: words, detail: 'Maria Reyes, Room 101' }), [tone, title]);
  const strong = page.locator('.toast strong');
  const inSight = () => strong.last().evaluate((el) => { const box = el.getBoundingClientRect(); return document.elementFromPoint(box.left + 5, (box.top + box.bottom) / 2) === el; }).catch(() => false);
  const room = () => page.evaluate(() => document.documentElement.style.getPropertyValue('--messages'));
  await page.getByRole('tab', { name: 'Long' }).click();
  await page.evaluate(() => window.scrollTo(0, 0));
  await say('good', 'Booking BK-000123 saved');
  await strong.waitFor();
  assert.equal(await inSight(), true, 'it is seen at once');
  assert.notEqual(await room(), '0px');
  await swipe();
  assert.equal(await inSight(), false, 'it went out of the way');
  assert.equal(await room(), '0px', 'no room is kept for it');
  await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
  assert.equal(await inSight(), true, 'it is at the end of the page');
  await say('good', 'Booking BK-000124 saved');
  await page.evaluate(() => window.scrollTo(0, 0));
  assert.equal(await inSight(), true, 'newer news is seen again');
  await say('bad', 'Booking BK-000125 was refused');
  await strong.nth(1).waitFor();
  await swipe();
  assert.equal(await inSight(), true, 'an error stays');
  await done(page);
});

check('On a phone the whole width of an A4 paper is seen, and it can be shown larger', async () => {
  const page = await open('#setup-gallery', { viewport: { width: 360, height: 740 } });
  await button(page, 'A4 sheet').click();
  const paper = page.locator('[data-print="guest-bill"]');
  await paper.waitFor();
  const cutOff = () => page.evaluate(() => {
    const box = document.querySelector('.sheet-holder');
    const right = Math.max(...[...box.querySelectorAll('*')].map((el) => el.getBoundingClientRect().right));
    return { over: right > box.getBoundingClientRect().right, scrolls: box.scrollWidth > box.clientWidth + 1, dialog: document.querySelector('dialog').scrollWidth > document.querySelector('dialog').clientWidth };
  });
  assert.deepEqual(await cutOff(), { over: false, scrolls: false, dialog: false });
  await button(page, 'Show it larger').click();
  assert.deepEqual(await cutOff(), { over: true, scrolls: true, dialog: false });
  await button(page, 'Show the whole width').click();
  assert.deepEqual(await cutOff(), { over: false, scrolls: false, dialog: false });
  await done(page);
});

check('A spreadsheet is saved as a file', async () => {
  const page = await open();
  const [file] = await Promise.all([page.waitForEvent('download'), button(page, 'Save as spreadsheet').click()]);
  assert.equal(file.suggestedFilename(), 'bills.csv');
  await done(page);
});

check('Changing role changes the menu, and a screen of another role says so', async () => {
  const page = await open('#setup-gallery');
  await page.locator('.rail-foot button').last().click();
  const roles = page.locator('dialog .choice-one');
  assert.ok(await roles.count() > 1);
  await roles.filter({ hasText: 'Housekeeping' }).click();
  await page.keyboard.press('Escape');
  assert.equal(await page.getByText('Building blocks is not open to your role').count(), 1);
  assert.equal(await page.locator('.parts').getByText('Building blocks').count(), 0);
  await done(page);
});

check('An unknown address offers a way on, and Back works', async () => {
  const page = await open('#setup-device');
  await page.evaluate(() => { location.hash = 'no-such-screen'; });
  await page.getByText('There is no such screen').waitFor();
  await page.goBack();
  await page.getByRole('heading', { name: 'This device' }).waitFor();
  await done(page);
});

check('The practice copy keeps what was saved, and shows the name in the business record', async () => {
  const page = await (await browser.newContext()).newPage();
  const start = () => page.evaluate(async () => {
    const [{ connect }, { session, newId }] = await Promise.all([import('/shell/connect.mjs'), import('/shell/session.mjs')]);
    const { store, users } = await connect({ baseUrl: null });
    return Object.assign(window, { store, newId, session }) && { users: users.length, kept: (await store.list('business')).length, name: session.get().tenant.name };
  });
  await page.goto(`${site.url}/config.json`);
  const before = await start();
  assert.ok(before.users >= 6);
  if (before.kept === 0) {
    await page.evaluate(async () => {
      const id = window.newId();
      await window.store.batch([{ op: 'create', contentType: 'business', id, data: { Name: 'Sample Bakery', Kind: 'Shop', Address: '1 Sample Road' } }], { key: id });
    });
    await page.waitForFunction(() => window.session.get().tenant.name === 'Sample Bakery');
  }
  const name = await page.evaluate(() => window.session.get().tenant.name);
  await page.reload();
  const after = await start();
  assert.equal(after.kept, Math.max(1, before.kept));
  assert.equal(after.name, name);
  await page.context().close();
});

check('It runs in a sandboxed frame where storage, printing and downloads are refused', async () => {
  const page = await (await browser.newContext({ viewport: { width: 1280, height: 800 } })).newPage();
  const problems = [];
  page.on('pageerror', (e) => problems.push(e.message));
  page.on('console', (m) => { if (['error', 'warning'].includes(m.type()) && !NOT_INSTALLED.test(m.location().url)) problems.push(`${m.text()} ${m.location().url}`); });
  await page.route('**/host.html', (route) => route.fulfill({ contentType: 'text/html', body: `<iframe sandbox="allow-scripts" style="width:1200px;height:760px" src="${site.url}/index.html#setup-gallery"></iframe>` }));
  await page.goto(`${site.url}/host.html`);
  const frame = page.frameLocator('iframe');
  await frame.locator('h1').waitFor();
  await frame.getByLabel('Note').fill('Typed in a frame');
  await frame.locator('.parts').getByText('This device').click();
  await frame.getByText('Only until this page closes').waitFor();
  await frame.locator('.parts').getByText('Building blocks').click();
  assert.equal(await frame.getByLabel('Note').inputValue(), 'Typed in a frame');
  await frame.getByRole('button', { name: 'Save as spreadsheet' }).click();
  assert.match(await frame.getByLabel('Text to copy').inputValue(), /^Bill,Guest,Arrived/);
  await page.keyboard.press('Escape');
  await frame.getByRole('button', { name: 'Till slip' }).click();
  assert.match(await frame.locator('.sheet').innerText(), /Not an official receipt/);
  assert.equal(await frame.getByRole('button', { name: 'Print', exact: true }).count(), 0);
  await frame.getByRole('button', { name: 'Copy as text' }).click();
  assert.match(await frame.getByLabel('Text to copy').inputValue(), /Pancit canton[\s\S]*Not an official receipt/);
  await frame.getByRole('button', { name: 'Copy the text' }).click();
  await frame.getByText(/^Copied|^The text is marked/).waitFor();
  await page.keyboard.press('Escape');
  await page.keyboard.press('Control+p');
  await page.keyboard.press('Escape');
  const parts = await frame.locator('.parts > ul > li > a').count();
  assert.ok(parts > 1);
  for (let i = 0; i < parts; i++) { await frame.locator('.parts > ul > li > a').nth(i).click(); await frame.locator('h1').waitFor(); }
  assert.deepEqual(problems, []);
  await page.context().close();
});

check('Once kept, it opens without internet', async () => {
  const own = await serve({ roots, extra: { ...gallery, '/config.json': '{ "baseUrl": null, "offline": true }' } });
  const page = await open('#setup-device', { url: own.url });
  await page.getByText('Yes, opens without internet').waitFor({ timeout: 15000 });
  await own.close();
  await page.reload();
  await page.locator('h1').waitFor();
  assert.equal(await page.locator('h1').innerText(), 'This device');
  await done(page);
});

let failed = 0;
const only = process.argv[2] ?? '';
const chosen = checks.filter((c) => c.name.includes(only));
assert.ok(chosen.length > 0, `no check is called "${only}"`);
for (const { name, fn } of chosen) {
  try { await fn(); console.log(`ok   ${name}`); } catch (error) { failed++; console.log(`FAIL ${name}\n     ${String(error.stack ?? error).split('\n').slice(0, 14).join('\n     ')}`); }
}
await browser.close();
await site.close();
console.log(`${chosen.length - failed} of ${chosen.length} passed`);
process.exit(failed ? 1 : 0);
