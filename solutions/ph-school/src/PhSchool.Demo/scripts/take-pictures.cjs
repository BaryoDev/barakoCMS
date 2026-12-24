// Takes the pictures for "The real system" from a running host, in a school it makes for them:
//   PHSCHOOL_URL=http://localhost:8080 PHSCHOOL_ADMIN_PASSWORD_FILE=... PHSCHOOL_NEW_SCHOOL=kunwari node take-pictures.cjs <folder>
// With PICTURES_SCHOOL=<file outside the repository> it keeps the school there, and takes the pictures named after the folder again.
// It needs Playwright. Every record is made up, and every picture has a strip that says so.
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require('playwright');
const { makeSchool, finishYear } = require('./pictures-school.cjs');

const URL_ = process.env.PHSCHOOL_URL ?? 'http://localhost:8080';
const adminPassword = fs.readFileSync(process.env.PHSCHOOL_ADMIN_PASSWORD_FILE, 'utf8').trim();
const school = process.env.PHSCHOOL_NEW_SCHOOL ?? 'kunwari';
const [out, only] = [process.argv[2], process.argv[3]?.split(',')];
const kept = process.env.PICTURES_SCHOOL;
const SIZES = [['wide', 1100, 760], ['phone', 390, 760]];
const LIMIT = 200_000;

async function quiet(page) {
  await page.waitForTimeout(60);
  await page.waitForLoadState('networkidle');
  await page.waitForFunction(() => !document.querySelector('.busy'));
}

async function screen(browser, role, password, [, width, height]) {
  const page = await (await browser.newContext({ viewport: { width, height }, deviceScaleFactor: 2, colorScheme: 'light' })).newPage();
  page.setDefaultTimeout(90_000);
  await page.goto(URL_);
  await page.waitForSelector('[data-field=password]');
  for (const [field, value] of [['school', school], ['username', `${role}@${school}.example`], ['password', password]]) await page.fill(`[data-field=${field}]`, value);
  await page.click('button[type=submit]');
  await page.waitForSelector('#tabs a');
  await quiet(page);
  return {
    page,
    tab: async name => { await page.locator('#tabs').getByRole('link', { name, exact: true }).click(); await quiet(page); },
    press: async selector => { await page.locator(selector).first().click(); await quiet(page); },
    find: async name => { await page.fill('#search', name); await quiet(page); await page.locator('#learners button', { hasText: name }).first().click(); await quiet(page); },
  };
}

// The browser itself writes the WebP file, with the strip under the screen.
async function save(page, name, from) {
  if (from) await page.locator(from).first().evaluate(e => scrollTo(0, e.getBoundingClientRect().top + scrollY - 5));
  await page.mouse.move(0, 0);
  await page.evaluate(() => document.activeElement.blur());
  const png = await page.screenshot({ animations: 'disabled' });
  const webp = await page.context().newPage().then(async blank => {
    const url = await blank.evaluate(async data => {
      const image = await createImageBitmap(await (await fetch(data)).blob());
      const strip = 56;
      const canvas = Object.assign(document.createElement('canvas'), { width: image.width, height: image.height + strip });
      const pen = canvas.getContext('2d');
      pen.drawImage(image, 0, 0);
      pen.fillStyle = '#16223f';
      pen.fillRect(0, image.height, image.width, strip);
      pen.fillStyle = '#ffffff';
      pen.font = '700 28px system-ui, sans-serif';
      pen.textBaseline = 'middle';
      pen.fillText('Made-up learners', 32, image.height + strip / 2 + 1);
      return canvas.toDataURL('image/webp', 0.82);
    }, `data:image/png;base64,${png.toString('base64')}`);
    await blank.close();
    return Buffer.from(url.split(',')[1], 'base64');
  });
  if (webp.length > LIMIT) throw new Error(`${name} has ${webp.length} bytes`);
  fs.writeFileSync(path.join(out, `${name}.webp`), webp);
  console.log(`${name}.webp ${webp.length}`);
}

const gradesOf = async (o, made) => {
  await o.tab('Classes');
  await o.press(`[data-class="${made.classes[2]}"]`);
  await o.press('[data-term="1"]');
};

const TITLE = '#view h2';
// Name of the file, who is signed in, what is done, and where the picture begins on a phone and on a wide screen.
const EARLY = [
  ['enrolment', 'registrar', async o => { await o.tab('Enrolment'); await o.press('[data-show=Enrolled]'); }, TITLE, TITLE],
  ['learner', 'registrar', async o => { await o.tab('Learners'); await o.find('Bakya'); }, TITLE],
  ['payments', 'cashier', async o => { await o.tab('Payments'); await o.find('Bakya'); }, TITLE, TITLE],
  ['balances', 'cashier', async o => { await o.tab('Balances'); }, '#balances', TITLE],
  ['attendance', 'teacher', async o => { await o.tab('Attendance'); await o.page.fill('#day', '2026-06-15'); await o.page.locator('#day-list', { hasText: '15 June 2026' }).waitFor(); await quiet(o.page); }, '#day-list', TITLE],
  ['scores', 'teacher', async (o, made) => { await gradesOf(o, made); await o.press('[data-part=scores]'); }, '#add-item', TITLE],
  ['term-grades', 'teacher', async (o, made) => { await gradesOf(o, made); await o.press('[data-part=grades]'); await o.press('[data-steps] summary'); }, 'text="Grades of the first term"', 'text="Grades of the first term"'],
  ['vouchers', 'registrar', async o => { await o.tab('Vouchers'); }, 'text=/^Checked 7/', 'text="Check the voucher records"'],
  ['set-up', 'principal', async o => { await o.tab('School set-up'); }, TITLE],
];
const LATE = [
  ['report-card', 'registrar', async (o, made) => { await o.tab('Report cards'); await o.press(`[data-card="${made.learners[0].enrolment}"]`); }, 'text="Cards given out"', 'text="Cards given out"'],
  ['awards', 'principal', async o => { await o.tab('Report cards'); await o.press('[data-part=awards]'); }, '#award-counts', '#award-counts'],
];

async function take(browser, made, list) {
  for (const [name, role, open, onPhone, onWide] of list.filter(([name]) => !only || only.includes(name))) for (const size of SIZES) {
    const o = await screen(browser, role, made.password, size);
    await open(o, made);
    await save(o.page, `${name}-${size[0]}`, size[0] === 'phone' ? onPhone : onWide);
    if (process.env.PICTURES_TELL) await o.page.screenshot({ path: path.join(process.env.PICTURES_TELL, `${name}-${size[0]}.png`), fullPage: true });
    await o.page.context().close();
  }
}

const keep = made => { if (kept) fs.writeFileSync(kept, JSON.stringify(made), { mode: 0o600 }); return made; };

(async () => {
  fs.mkdirSync(out, { recursive: true });
  let made = kept && fs.existsSync(kept) ? JSON.parse(fs.readFileSync(kept, 'utf8')) : keep(await makeSchool(URL_, adminPassword, school));
  const browser = await chromium.launch();
  try {
    await take(browser, made, EARLY);
    if (!made.finished) { await finishYear(URL_, made); made = keep({ ...made, finished: true }); }
    await take(browser, made, LATE);
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });
