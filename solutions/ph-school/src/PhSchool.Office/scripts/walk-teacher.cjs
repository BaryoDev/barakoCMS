// The teacher: an item, a sheet of scores with one wrong score in it, and the attendance of a day.
async function teacher(world, t) {
  const o = await t.office('teacher');
  const { page } = o;
  const api = await t.signInToApi('sample-one', 'teacher');
  t.is('tabs of a teacher', await page.locator('#tabs a').allInnerTexts(), ['Classes', 'Attendance', 'Report cards']);
  await o.shot('classes');
  await t.press(page, '#classes tr:has-text("Sample Narra") button');
  await page.waitForSelector('[data-part=scores]');
  const cls = (await page.evaluate(() => history.state.with.cls));
  const learners = (await api.get(`/api/schools/classes/${cls}/learners?pageSize=100`)).items;
  await t.press(page, '[data-part=people]');
  t.is('the class list', await page.locator('#class-list tbody th').allInnerTexts(), learners.map(l => l.displayName));

  await t.press(page, '[data-part=scores]');
  const title = `Quiz ${world.run}`;
  await t.press(page, '#add-item');
  await o.field('Title', title);
  await o.field('Component', { label: 'Written work' });
  await o.field('HighestPossibleScore', '20');
  await o.field('GivenOn', '2027-07-02');
  await o.shot('add-item');
  await t.press(page, '#view form button[type=submit]');
  await t.saved(page);
  const column = page.locator('#scores thead th').filter({ hasText: title });
  const index = await column.evaluate(th => th.cellIndex - 1);
  const boxes = page.locator(`#scores input[data-c="${index}"]`);
  t.is('one box for each learner who is still in the section', await boxes.count(), learners.filter(l => l.status !== 'Moved').length);

  await boxes.nth(0).focus();
  await page.keyboard.type('18');
  await page.keyboard.press('Enter');
  await page.keyboard.type('25');
  await page.keyboard.press('ArrowDown');
  await page.keyboard.type('12.5');
  t.is('the button counts', await t.text(page, '#save-scores'), 'Save 3 scores');
  await t.press(page, '#save-scores');
  await page.waitForSelector('#outcome .message');
  t.ok('two are saved and the wrong one is named', /2 scores saved. 1 score not saved[^]*Quiz[^]*highest possible score is 20/.test(await t.text(page, '#outcome')));
  t.is('the wrong score stays', await boxes.nth(1).inputValue(), '25');
  await o.shot('scores-refused');
  const scores = async () => {
    const item = (await api.get(`/api/contents?contentType=class-record-item&filter[Title][eq]=${encodeURIComponent(title)}`)).items[0].id;
    const saved = (await api.get(`/api/contents?contentType=score&filter[Item][eq]=${item}&pageSize=100`)).items;
    return learners.map(l => saved.find(s => s.data.Enrolment === l.enrolmentId)?.data.Points ?? null).slice(0, 4);
  };
  t.is('the server has the two', await scores(), [18, null, 12.5, null]);
  await boxes.nth(1).fill('20');
  await boxes.nth(0).fill('17');
  await t.press(page, '#save-scores');
  await page.waitForSelector('#outcome .done');
  t.is('the server has the new ones', await scores(), [17, 20, 12.5, null]);
  t.is('nothing is left to save', await t.text(page, '#save-scores'), 'Every score is saved');
  await o.shot('scores');

  // What the server refuses is named, the rest is sent again, and a score that changed elsewhere is not written over.
  await page.route('**/classes/*/scores', route => route.fulfill({ status: 400, contentType: 'application/json', body: JSON.stringify({ errors: [{ name: 'scores[1]', reason: 'A made-up reason.' }] }) }), { times: 1 });
  await boxes.nth(3).fill('8');
  await boxes.nth(4).fill('7');
  await t.press(page, '#save-scores');
  t.ok('the refused one is named', /1 score saved. 1 score not saved[^]*A made-up reason/.test(await t.text(page, '#outcome')));
  t.is('and the other one is saved', await scores(), [17, 20, 12.5, 8]);
  await t.press(page, '#save-scores');
  await t.saved(page);
  o.refusals++;
  const item = (await api.get(`/api/contents?contentType=class-record-item&filter[Title][eq]=${encodeURIComponent(title)}`)).items[0].id;
  const mine = (await api.get(`/api/contents?contentType=score&filter[Item][eq]=${item}&pageSize=100`)).items.find(s => s.data.Enrolment === learners[0].enrolmentId);
  await api.ask('PUT', `/api/contents/${mine.id}`, { data: { ...mine.data, Points: 5 } });
  o.refusals++;
  await boxes.nth(0).fill('6');
  await t.press(page, '#save-scores');
  t.ok('a score changed elsewhere is told', (await t.text(page, '#outcome')).includes('Somebody else saved 5 here'));
  t.is('and not written over', (await scores())[0], 5);
  await t.press(page, '#save-scores');
  t.is('a second save replaces it', (await scores())[0], 6);

  // The scores arrive and the answer is lost. Then one is typed anew before the next press.
  await page.route('**/classes/*/scores', async route => { await route.fetch(); await route.abort(); }, { times: 1 });
  await boxes.nth(3).fill('3');
  await t.press(page, '#save-scores');
  t.ok('a lost answer is told', (await t.text(page, '#outcome')).includes('nobody knows yet whether it was saved'));
  await boxes.nth(3).fill('4');
  await t.press(page, '#save-scores');
  t.ok('the first press had worked', (await t.text(page, '#outcome')).includes('It worked the first time you pressed'));
  t.is('what is typed now stays', [await boxes.nth(3).inputValue(), (await scores())[3]], ['4', 3]);
  await t.press(page, '#save-scores');
  t.is('and is saved by the next press', (await scores())[3], 4);
  o.log.console = o.log.console.filter(m => !m.includes('ERR_FAILED'));
  o.refusals++;

  await boxes.nth(5).fill('9');
  o.log.dialog = null;
  await t.press(page, '#tabs >> text="Attendance"');
  t.ok('leaving with an unsaved score asks first', o.log.dialog?.includes('not saved'));

  await attendance(o, t, api, world);
  await o.end();
}

async function attendance(o, t, api, world) {
  const { page } = o;
  // Another day for each run, on a school day after everybody is enrolled.
  const day = new Date(Date.UTC(2027, 6, 5) + (Number(world.lrn.slice(-6)) % 200) * 86400000).toISOString().slice(0, 10);
  await page.fill('#day', day);
  await page.locator('#day').dispatchEvent('change');
  await t.quiet(page);
  await page.waitForSelector('#roll');
  const rows = page.locator('#roll li');
  const people = await rows.count();
  t.ok('learners to mark', people >= 8);
  await rows.nth(0).locator('[data-mark=absent]').click();
  await rows.nth(0).locator('input').fill(`Fever ${t.NASTY}`);
  await rows.nth(1).locator('[data-mark=late]').click();
  await page.click('#rest-present');
  t.is('counts', await page.locator('#counts dd').allInnerTexts(), [String(people - 2), '1', '1', '0']);
  await o.shot('attendance');
  await t.press(page, '#save-day');
  await page.waitForSelector('#outcome .done');
  const marks = async () => (await api.get(`/api/contents?contentType=attendance-day&filter[Day][eq]=${day}&pageSize=100`)).items.map(i => i.data.Mark);
  t.is('the server has everybody', [(await marks()).length, (await marks()).filter(m => m === 'absent').length], [people, 1]);
  await rows.nth(0).locator('[data-mark=late]').click();
  await t.press(page, '#save-day');
  await page.waitForSelector('#outcome .done');
  t.is('a changed mark replaces the old one', [(await marks()).length, (await marks()).filter(m => m === 'absent').length], [people, 0]);
  await rows.nth(1).locator('[data-mark=late]').click();
  await t.press(page, '#save-day');
  await page.waitForSelector('#outcome .panel');
  t.is('nothing stands over the box to type in', await page.evaluate(() => {
    const box = document.activeElement.getBoundingClientRect();
    return [0.1, 0.9].map(part => document.elementFromPoint(box.left + 20, box.top + box.height * part) === document.activeElement);
  }), [true, true]);
  await o.shot('take-back-a-mark');
  await o.field('reason', 'Sample reason');
  await t.press(page, '#outcome button[type=submit]');
  await t.saved(page);
  const cleared = async () => (await api.get(`/api/contents?contentType=attendance-day&filter[Day][eq]=${day}&pageSize=100`)).items.filter(i => i.data.Cleared).map(i => [i.data.Mark, i.data.ClearReason]);
  t.is('a mark is taken back with its reason', [await cleared(), await page.locator('#counts [data-count=none]').innerText()], [[['late', 'Sample reason']], '1']);
  await page.click('text="Day before"');
  await t.quiet(page);
  await t.press(page, 'text="Day after"');
  t.is('and is not there when the day is opened again', await page.locator('#counts [data-count=none]').innerText(), '1');
  await rows.nth(1).locator('[data-mark=present]').click();
  await t.press(page, '#save-day');
  await t.saved(page);
  t.is('and can be marked again', [(await marks()).length, await cleared()], [people, []]);
  await page.reload();
  await page.waitForSelector('#day');
  await page.fill('#day', day);
  await page.locator('#day').dispatchEvent('change');
  await page.waitForSelector('#roll');
  await t.quiet(page);
  t.is('the marks are there after a reload', await page.locator('#roll [aria-pressed=true]').count(), people);
  t.ok('a remark is text', (await page.locator('#roll li input').first().inputValue()).includes(t.NASTY));
}

module.exports = { teacher };
