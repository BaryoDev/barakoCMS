// What must not happen: another school's records, a lost page after a refusal, work lost when the session ends.
async function safety(world, t) {
  await otherSchool(world, t);
  await refusedCalmly(world, t);
  await sessionEnds(world, t);
}

async function otherSchool(world, t) {
  const one = await t.signInToApi('sample-one', 'registrar');
  const two = await t.signInToApi('sample-two', 'registrar');
  const theirs = (await one.all('learner'));
  t.ok('the first school has learners', theirs.length >= 8);
  t.is('a learner of the other school by id', (await two.ask('GET', `/api/contents/${theirs[0].id}`)).status, 404);
  const o = await t.office('registrar', 'sample-two');
  const { page } = o;
  const own = (await two.all('learner'));
  t.ok('the second school has learners', own.length > 0);
  await page.fill('#search', 'halimbawa');
  await t.quiet(page);
  t.is('only the own learners', (await page.locator('#learners [data-learner]').evaluateAll(all => all.map(b => b.dataset.learner))).sort(), own.map(l => l.id).sort());
  await page.evaluate(id => { history.pushState({ screen: 'learners', with: { learner: id } }, '', '#learners'); }, theirs[0].id);
  await page.reload();
  await page.waitForSelector('.message');
  t.ok('an id of the other school opens nothing', (await t.text(page, '#view')).includes('not in the records of your school'));
  await o.shot('other-school');
  o.refusals = 1;
  await o.end();
}

async function refusedCalmly(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  await t.press(page, '#add-learner');
  await o.field('LastName', 'Kunwari');
  await o.field('FirstName', 'Subok');
  await o.field('Sex', { label: 'Male' });
  await o.field('BirthDate', '2015-03-04');
  await page.route('**/api/contents', route => route.fulfill({ status: 403, body: '' }));
  await t.press(page, 'form button[type=submit]');
  t.ok('a refusal is told in words', (await t.text(page, 'form .message')).includes('Your role may not do this'));
  t.is('what was typed stays', await page.inputValue('[data-field=LastName]'), 'Kunwari');
  await o.shot('refused');
  await page.unroute('**/api/contents');
  await page.click('text="Cancel"');
  o.refusals = 1;
  await o.end();
}

async function sessionEnds(world, t) {
  const o = await t.office('cashier');
  const { page } = o;
  let bearer = '';
  page.on('request', r => { bearer = r.headers().authorization ?? bearer; });
  await page.fill('#search', 'HalimbawaA');
  await t.press(page, '#learners button');
  await page.waitForSelector('#pay');
  await t.press(page, '#pay');
  await o.field('amount', '123.45');
  await o.field('description', 'typed before the session ended');
  // Asked and answered first, so the next press goes to the server.
  await o.field('paidOn', '2027-06-30');
  await page.click('#working button[type=submit]');
  await page.waitForSelector('[data-sure]');
  // Ends the session at the server, as an administrator would. The next request is answered 401.
  const headers = { Authorization: bearer, 'X-Tenant': 'sample-one' };
  t.ok('the session is ended', (await fetch(`${world.URL}/api/auth/logout`, { method: 'POST', headers })).ok);
  await page.route('**/payments', async (route, request) => {
    if (request.headers().authorization && !world.ended) { world.ended = true; await route.fulfill({ status: 401, body: '' }); } else await route.continue();
  });
  await page.click('[data-sure]');
  await page.waitForSelector('#cover:not([hidden]) [data-field=password]');
  t.is('no record is on the page while it asks', await page.locator('#main').isVisible(), false);
  await o.shot('sign-in-again');
  await page.fill('#cover [data-field=password]', world.password);
  await page.keyboard.press('Enter');
  await page.waitForSelector('.done:focus');
  t.ok('the payment went through after signing in again', (await t.text(page, '#posted')).includes('₱123.45'));
  world.ended = false;
  await page.unroute('**/payments');
  o.refusals = 2;
  await o.end();
}

module.exports = { safety };
