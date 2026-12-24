// Does what docs/first-term.md says, with the words of its steps, in a school made for it. It finds every box and
// button by what stands on the screen, so a step of the guide that is not true any more stops it.
//   PHSCHOOL_URL=http://localhost:8080 PHSCHOOL_ADMIN_PASSWORD_FILE=... node first-term.cjs [folder for screenshots]
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require('playwright');

const URL_ = process.env.PHSCHOOL_URL ?? 'http://localhost:8080';
const adminPassword = fs.readFileSync(process.env.PHSCHOOL_ADMIN_PASSWORD_FILE, 'utf8').trim();
const shots = process.argv[2];
const school = process.env.PHSCHOOL_NEW_SCHOOL ?? `kunwari-${Date.now().toString(36)}`;
const PASSWORD = 'Sample.first.12345';
const at = role => `${role}@${school}.example`;
const expect = (what, value) => { if (!value) throw new Error(`Not so: ${what}`); };

let browser;
let number = 0;

async function signIn(username, password, opens = '#tabs a') {
  const page = await (await browser.newContext({ viewport: { width: 1280, height: 900 }, acceptDownloads: true })).newPage();
  page.setDefaultTimeout(8000);
  const problems = [];
  page.on('pageerror', e => problems.push(e.message));
  const open = new Set();
  page.on('request', r => { if (!r.url().endsWith('/auth/logout')) open.add(r); });
  for (const over of ['requestfinished', 'requestfailed']) page.on(over, r => open.delete(r));
  // Playwright calls a page idle once and for all, so the open requests are counted here.
  const quiet = async () => {
    for (let still = 0, i = 0; still < 3; i++) { if (i > 250) throw new Error(`Still waiting for ${[...open].map(r => `${r.method()} ${r.url()}`)}`); await page.waitForTimeout(40); still = open.size ? 0 : still + 1; }
    await page.waitForFunction(() => !document.querySelector('.busy'));
  };
  const inside = () => page.locator('#view');
  const it = {
    page,
    tab: async name => { await page.locator('#tabs').getByRole('link', { name, exact: true }).click(); await quiet(); },
    type: async (label, value, nth = -1) => {
      const boxes = inside().getByLabel(new RegExp(`^\\s*${label.replace(/[()]/g, '\\$&')}\\s*(\\(if any\\))?\\s*$`)).locator('visible=true');
      const box = nth < 0 ? boxes.last() : boxes.nth(nth);
      if (await box.evaluate(b => b.tagName) === 'SELECT') {
        const options = await box.locator('option').allInnerTexts();
        const found = options.find(o => o === value) ?? options.find(o => o.startsWith(value));
        expect(`"${label}" offers "${value}": ${options.join(' | ')}`, found);
        await box.selectOption({ label: found });
      } else await box.fill(value);
      await quiet();
    },
    press: async (name, nth = 0) => {
      const button = page.locator('#view, #tools').getByRole('button', { name, exact: true }).locator('visible=true').nth(nth);
      await button.click();
      await quiet();
      const sure = page.locator('[data-sure]:visible');
      if (await sure.count()) { await sure.click(); await quiet(); }
    },
    sees: async text => {
      const said = async () => { const all = await inside().innerText(); return text instanceof RegExp ? text.test(all) : all.includes(text); };
      for (let i = 0; i < 40; i++) { if (await said()) return; await page.waitForTimeout(200); }
      expect(`the page says "${text}": ${(await inside().innerText()).slice(0, 1500)}`, false);
    },
    shot: async () => { if (shots) await page.screenshot({ path: path.join(shots, `guide-${String(++number).padStart(2, '0')}.png`), fullPage: true }); },
    quiet,
    leave: async () => { expect(`no mistake in the page: ${problems}`, !problems.length); await it.press('Sign out'); await page.waitForSelector('[data-field=password]'); await page.context().close(); },
  };
  await page.goto(URL_);
  await it.type('Short name of the school', school);
  await it.type('Your sign-in name', username);
  await it.type('Password', password);
  await it.press('Sign in');
  await page.waitForSelector(opens);
  await quiet();
  return it;
}

const PARTS = {};

PARTS.school = async () => {
  const admin = await signIn('admin', adminPassword, '#another-school');
  await admin.type('Full name of the school', 'Kunwari School (made up)');
  await admin.press('Make this school');
  await admin.page.waitForSelector('#tabs a');
  await admin.tab('Staff');
  for (const [role, second] of [['Principal'], ['Registrar'], ['Cashier'], ['Teacher']]) {
    await admin.press('Add a person');
    await admin.type('E-mail, which is also the sign-in name', at(role.toLowerCase()));
    await admin.type('Role', role, 0);
    if (second) await admin.type('Second role', second);
    await admin.type('First password', PASSWORD);
    await admin.press('Add this person');
    await admin.sees(`${at(role.toLowerCase())} can sign in now.`);
  }
  await admin.shot();
  await admin.leave();
  const teacher = await signIn(at('teacher'), PASSWORD);
  await teacher.press('My account');
  await teacher.type('Your name, as others see it', 'Kunwari Guro');
  await teacher.press('Save the name');
  await teacher.sees('Your name is saved.');
  await teacher.leave();
};

const TERMS = [['First term', '2027-06-14', '2027-09-17'], ['Second term', '2027-09-27', '2027-12-17'], ['Third term', '2028-01-10', '2028-03-31']];
const LEARNERS = [['Halimbawa', 'Subok Una', 'Female'], ['Kunwari', 'Subok Dalawa', 'Male'], ['Panggap', 'Subok Tatlo', 'Male']];
const addTo = async (it, name, answers, save = 'Save') => {
  await it.press(`Add ${name}`);
  for (const [label, value, nth] of answers) await it.type(label, value, nth);
  await it.press(save);
  await it.sees(/ is saved\./);
};

PARTS.setup = async () => {
  const head = await signIn(at('principal'), PASSWORD);
  await head.tab('School set-up');
  await addTo(head, 'a school year', [['Year it starts in', '2027'], ['First day', '2027-06-14', 0], ['Last day', '2028-03-31'], ['Day on which ages are counted', '2027-10-31'], ['First day of enrolment', '2027-05-03']]);
  for (const [i, [name, from, to]] of TERMS.entries()) await addTo(head, 'a term', [['Number', String(i + 1)], ['Name', name], ['First day', from], ['Last day', to], ...(i === 0 ? [['Class days', '2']] : [])]);
  await addTo(head, 'the grading rules', [['How the school uses the order', 'As written']]);
  await head.shot();
  await head.press('School details');
  await addTo(head, 'the school details', [['Name', 'Kunwari School (made up)', 0]]);
  await head.press('Sections and classes');
  await addTo(head, 'a section', [['Name', 'Sampaguita', 0], ['Grade level', 'Grade 7'], ['Adviser', 'Kunwari Guro', 0], ['Seats', '40']]);
  await head.shot();
  for (const [name, code] of [['Mathematics', 'math'], ['Filipino', 'fil']]) await addTo(head, 'a subject', [['Name', name], ['Short code', code]]);
  for (const name of ['Mathematics', 'Filipino']) await addTo(head, 'a class', [['Subject', name], ['Section', 'Grade 7 Sampaguita'], ['Teacher', 'Kunwari Guro', 0]]);
  await head.shot();
  await head.press('Fees');
  for (const [name, code, amount] of [['Tuition', 'TUI', '30000'], ['Books', 'BKS', '4500.50']]) await addTo(head, 'a fee', [['Name', name], ['Short code', code], ['Grade level', 'Grade 7'], ['Amount', amount], ['Category', name === 'Tuition' ? 'Tuition' : 'Other']]);
  await addTo(head, 'a payment plan', [['Short code', 'three'], ['Name', 'Down payment and two dates'], ['Odd centavos go to', 'First'], ['Down payment', '10000', 0], ['Down payment is due on', '2027-06-14']]);
  for (const [n, day] of [['1', '2027-08-16'], ['2', '2027-11-15']]) await addTo(head, 'a due date', [['Number', n], ['Due on', day]]);
  await head.shot();
  await head.leave();
};

PARTS.learners = async () => {
  const registrar = await signIn(at('registrar'), PASSWORD);
  for (const [last, first, sex] of LEARNERS) {
    await registrar.tab('Learners');
    await registrar.type('Find a learner by name or whole LRN', last);
    await registrar.sees('0 learners found.');
    await registrar.press('Add a learner');
    for (const [label, value] of [['Last name', last], ['First name', first], ['Sex', sex], ['Birth date', '2015-03-04'], ['Middle name', 'Gitna'], ['Mother\u2019s maiden name', 'Kunwaring Dalaga']]) await registrar.type(label, value);
    await registrar.shot();
    await registrar.press('Add the learner', 0);
    await registrar.type('Grade level', 'Grade 7');
    await registrar.type('Section', 'Sampaguita');
    await registrar.type('The learner is', 'New to this school');
    await registrar.press('Save the application');
    await registrar.sees('The application is saved.');
    await addTo(registrar, 'a parent or guardian', [['Name', `Kunwaring magulang ni ${last}`, 0], ['Relationship', 'Mother'], ['Phone', '0000 000 0000']]);
  }
  await registrar.shot();
  await registrar.leave();
  const cashier = await signIn(at('cashier'), PASSWORD);
  await cashier.tab('Charge fees');
  await cashier.type('Grade level', 'Grade 7');
  await cashier.type('Date of the charges', '2027-06-10');
  await cashier.press('Show what will be charged');
  await cashier.shot();
  await cashier.press('Charge 3 learners');
  await cashier.sees('3 learners charged');
  await cashier.leave();
  const again = await signIn(at('registrar'), PASSWORD);
  for (const [last] of LEARNERS) {
    await again.tab('Learners');
    await again.type('Find a learner by name or whole LRN', last);
    await again.sees('1 learner found.');
    await again.page.getByRole('button', { name: `${last}, ` }).click();
    await again.quiet();
    await again.press('Enrol');
    await again.type('Date of enrolment', '2027-06-14');
    await again.press('Enrol the learner');
    await again.sees('The learner is enrolled.');
    await again.press('Set the first day present');
    await again.type('First day the learner was present', '2027-06-14');
    await again.press('Save the day');
    await again.sees('The first day present is saved.');
  }
  await again.shot();
  await again.leave();
};

const NAMES = LEARNERS.map(([last, first]) => `${last}, ${first} G.`);
const openLearner = async (it, tab, last) => {
  await it.tab(tab);
  await it.type('Find a learner by name or whole LRN', last);
  await it.sees('1 learner found.');
  await it.page.getByRole('button', { name: `${last}, ` }).click();
  await it.quiet();
};

PARTS.weeks = async () => {
  const teacher = await signIn(at('teacher'), PASSWORD);
  await teacher.tab('Attendance');
  for (const day of ['2027-06-14', '2027-06-15']) {
    await teacher.type('Day', day, 0);
    await teacher.press('Mark the others present');
    if (day.endsWith('15')) await teacher.page.getByRole('group', { name: NAMES[1] }).getByRole('button', { name: 'Absent' }).click();
    await teacher.press('Save 3 marks');
    await teacher.sees('3 marks saved');
  }
  await teacher.shot();
  await teacher.leave();
  const cashier = await signIn(at('cashier'), PASSWORD);
  await openLearner(cashier, 'Payments', LEARNERS[0][0]);
  await cashier.press('Post a payment');
  for (const [label, value] of [['Amount in pesos', '10000'], ['Paid on', '2027-06-14'], ['Receipt number', 'OR-0001']]) await cashier.type(label, value);
  await cashier.press('Post the payment');
  await cashier.sees('10,000.00 is posted.');
  await cashier.sees('24,500.50');
  await cashier.shot();
  await cashier.leave();
};

const ITEMS = [['Quiz 1', 'Written work', '20'], ['Project 1', 'Performance task', '50'], ['Test 1', 'First summative test', '40'], ['Test 2', 'Second summative test', '40'], ['Examination', 'Term examination', '50']];

async function scoresOf(teacher, subject, [term, from], share) {
  await teacher.tab('Classes');
  await teacher.press(subject);
  await teacher.press(term);
  for (const [title, counts, highest] of ITEMS) {
    await teacher.press('Add an item');
    for (const [label, value] of [['Title', title], ['Counts for', counts], ['Highest possible score', highest], ['Given on', from]]) await teacher.type(label, value);
    await teacher.press('Save');
    await teacher.sees('The item is added.');
  }
  for (const [title, , highest] of ITEMS) for (const [i, name] of NAMES.entries()) await teacher.page.getByLabel(`${name}, ${title}, out of ${highest}`, { exact: true }).fill(String(Math.round(highest * (share + i * 0.05))));
  await teacher.press('Save 15 scores');
  await teacher.sees('15 scores saved.');
}

async function lock(teacher, term) {
  await teacher.press('Term grades');
  await teacher.shot();
  await teacher.press(`Lock the ${term.toLowerCase()}`);
  await teacher.sees('All 3 learners have a grade.');
  await teacher.press(`Yes, lock the ${term.toLowerCase()}`);
  await teacher.sees(`The ${term.toLowerCase()} is locked. Every learner has a grade in it.`);
}

PARTS.term = async () => {
  const teacher = await signIn(at('teacher'), PASSWORD);
  for (const subject of ['Mathematics', 'Filipino']) { await scoresOf(teacher, subject, TERMS[0], 0.7); await teacher.shot(); await lock(teacher, TERMS[0][0]); }
  await teacher.leave();
  const registrar = await signIn(at('registrar'), PASSWORD);
  await giveOut(registrar, TERMS[0][0], 1, true);
  await registrar.leave();
};

async function giveOut(it, term, version, look) {
  await it.tab('Report cards');
  await it.press(NAMES[0]);
  await it.press(`Through the ${term.toLowerCase()}`);
  await it.press('Give out this card');
  if (look) await it.shot();
  await it.page.locator('#card-work button[type=submit]').click();
  await it.sees(`The card is given out as version ${version}.`);
  const [file] = await Promise.all([it.page.waitForEvent('download'), it.press('Save the Excel file')]);
  expect('the file of the card is an Excel file', file.suggestedFilename().endsWith('.xlsx'));
}

PARTS.checks = async () => {
  const registrar = await signIn(at('registrar'), PASSWORD);
  await registrar.tab('Official forms');
  await registrar.press('Check for the LIS');
  await registrar.type('Learners of', 'Grade 7 Sampaguita');
  await registrar.sees('3 learners looked at: 0 mistakes');
  await registrar.shot();
  await registrar.tab('Vouchers');
  await registrar.sees('Nothing to check yet: no billing lines for this school year.');
  await registrar.leave();
};

PARTS.mistakes = async () => {
  let it = await signIn(at('principal'), PASSWORD);
  await it.tab('Classes');
  await it.press('Mathematics');
  await it.press('First term');
  await it.press('Term grades');
  await it.press('Open it again');
  await it.type('Why', 'A score was typed in the wrong row.');
  await it.press('Open the first term again');
  await it.sees('The first term is open again.');
  await it.leave();

  // Once every class of the section is locked, its attendance is kept too, so this comes first.
  it = await signIn(at('teacher'), PASSWORD);
  await it.tab('Attendance');
  await it.type('Day', '2027-06-15', 0);
  await it.page.getByRole('group', { name: NAMES[1] }).getByRole('button', { name: 'Late' }).click();
  await it.press('Save 1 mark');
  await it.sees('1 mark saved');
  await it.tab('Classes');
  await it.press('Mathematics');
  await it.press('First term');
  await it.press('Scores');
  await it.page.getByLabel(`${NAMES[0]}, Examination, out of 50`, { exact: true }).fill('45');
  await it.press('Save 1 score');
  await it.sees('1 score saved.');
  await lock(it, 'First term');
  await it.leave();

  it = await signIn(at('registrar'), PASSWORD);
  await it.tab('Report cards');
  await it.press(NAMES[0]);
  await it.sees('1 thing in the records is not the same any more');
  await it.shot();
  await giveOut(it, 'First term', 2);
  await it.leave();

  it = await signIn(at('cashier'), PASSWORD);
  await openLearner(it, 'Payments', LEARNERS[0][0]);
  await it.page.getByRole('button', { name: 'Void Payment OR-0001' }).click();
  await it.type('Voided on', '2027-06-14');
  await it.type('Reason', 'Typed for the wrong learner.');
  await it.press('Void \u20b110,000.00');
  await it.sees('is voided. It stays in the list, crossed out.');
  // A fee that was charged with a wrong amount: void it, and charge the right one.
  await it.page.getByRole('button', { name: /^Void Charge/ }).last().click();
  await it.type('Voided on', '2027-06-14');
  await it.type('Reason', 'The amount was wrong.');
  await it.page.locator('#working button[type=submit]').click();
  await it.quiet();
  await it.sees('is voided. It stays in the list, crossed out.');
  await it.press('Add a discount, refund or extra charge');
  for (const [label, value] of [['Kind of entry', 'Extra charge'], ['Amount in pesos', '4400.50'], ['Date', '2027-06-14'], ['Reference number', 'MEMO-1'], ['What it is for', 'Books, right amount']]) await it.type(label, value);
  await it.press('Post it');
  await it.sees('4,400.50 is posted.');
  await it.shot();
  await it.leave();

  it = await signIn(at('registrar'), PASSWORD);
  await openLearner(it, 'Learners', LEARNERS[2][0]);
  await it.press('Change the details');
  await it.type('First name', 'Subok Tatlong');
  await it.press('Save the change');
  await it.sees('Panggap, Subok Tatlong');
  await it.press('Finish the year');
  await it.type('Last day', '2028-03-31');
  await it.press('Mark the year as completed');
  await it.press('It was completed by mistake');
  await it.type('Why it was a mistake', 'Pressed for the wrong learner.');
  await it.press('Take back the completion');
  await it.sees('The learner is enrolled again.');
  await it.press('Change the details');
  await it.type('First name', LEARNERS[2][1]);
  await it.press('Save the change');
  await it.press('Back to all learners');
  await it.press('Add a learner');
  for (const [label, value] of [['Last name', 'Doble'], ['First name', 'Subok'], ['Sex', 'Male'], ['Birth date', '2015-03-04']]) await it.type(label, value);
  await it.press('Add the learner');
  await it.type('Grade level', 'Grade 7');
  await it.type('The learner is', 'New to this school');
  await it.press('Save the application');
  await it.press('Cancel this');
  await it.type('Reason', 'Entered twice.');
  await it.press('Cancel it');
  await it.sees('The learner is cancelled.');
  await it.leave();

  it = await signIn('admin', adminPassword);
  await it.tab('Staff');
  await it.page.locator('tr', { hasText: at('teacher') }).or(it.page.locator('tr', { hasText: 'Kunwari Guro' })).getByRole('button', { name: /^New password/ }).click();
  await it.shot();
  await it.leave();
};

PARTS.year = async () => {
  let it = await signIn(at('principal'), PASSWORD);
  await it.tab('School set-up');
  for (const [name] of TERMS.slice(1)) {
    await it.page.locator('tr', { hasText: name }).getByRole('button', { name: /^Change/ }).click();
    await it.quiet();
    await it.type('Class days', '1');
    await it.press('Save the change');
    await it.sees(/ is saved\./);
  }
  await it.leave();
  it = await signIn(at('teacher'), PASSWORD);
  for (const [i, term] of TERMS.slice(1).entries()) {
    await it.tab('Attendance');
    await it.type('Day', term[1], 0);
    await it.press('Mark the others present');
    await it.press('Save 3 marks');
    for (const subject of ['Mathematics', 'Filipino']) { await scoresOf(it, subject, term, 0.8 + i * 0.05); await lock(it, term[0]); }
  }
  await it.leave();
  it = await signIn(at('registrar'), PASSWORD);
  await it.tab('Report cards');
  await it.press('End of the year');
  await it.shot();
  await giveOut(it, 'Third term', 1, true);
  await it.shot();
  await it.tab('Report cards');
  await it.press('Awards');
  await it.shot();
  await openLearner(it, 'Learners', LEARNERS[0][0]);
  await it.press('Finish the year');
  await it.type('Last day', '2028-03-31');
  await it.press('Mark the year as completed');
  await it.sees('The learner completed the year.');
  await it.leave();
};

(async () => {
  browser = await chromium.launch();
  let failed = null;
  const only = process.env.GUIDE_PARTS ? process.env.GUIDE_PARTS.split(',') : null;
  for (const [name, part] of Object.entries(PARTS)) {
    if (failed || only && !only.includes(name)) continue;
    try { await part(); console.log(`${name}: as the guide says`); } catch (e) {
      failed = e;
      console.log(`${name}: ${e.stack}`);
      const page = browser.contexts().at(-1)?.pages().at(-1);
      if (page && shots) await page.screenshot({ path: path.join(shots, 'guide-stopped.png'), fullPage: true });
      if (page && process.env.GUIDE_TELL) console.log(await page.locator('body').innerText());
    }
  }
  await browser.close();
  process.exit(failed ? 1 : 0);
})();
