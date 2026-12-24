// The registrar and the cashier: a new learner from the application to the first payment and its void.
const learnerRow = (page, name) => page.locator('#learners button', { hasText: name }).first();

async function registrar(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  const api = await t.signInToApi('sample-one', 'registrar');
  await o.shot('learners');
  t.ok('nobody is listed before something is typed', (await t.text(page, '#found')).includes('Type at least two letters'));
  await page.fill('#search', 'HalimbawaA');
  await t.quiet(page);
  const all = (await api.all('learner')).filter(l => /halimbawaa/i.test(`${l.data.LastName} ${l.data.FirstName} ${l.data.MiddleName}`));
  t.is('learners found', await t.text(page, '#found [role=status]'), `${all.length} learner${all.length === 1 ? '' : 's'} found.`);

  await t.press(page, '#add-learner');
  await o.shot('add-learner-empty');
  await t.press(page, 'form button[type=submit]');
  t.ok('an empty form says what is needed', (await page.locator('.error:visible').allInnerTexts()).includes('Last name is needed.'));
  await o.field('Lrn', '12');
  await o.field('LastName', world.lastName);
  await o.field('FirstName', 'Subok');
  await o.field('BirthDate', '2015-02-03');
  await o.field('Sex', { label: 'Female' });
  await t.press(page, 'form button[type=submit]');
  t.is('the name stays after a refusal', await page.inputValue('[data-field=LastName]'), world.lastName);
  await o.shot('add-learner-refused');
  await o.field('Lrn', world.lrn);
  await o.field('LastName', `${world.lastName}<b>`);
  await t.press(page, 'form button[type=submit]');
  t.ok('the reason of the server stands at the name', (await page.locator('[id$=LastName-error]').innerText()).includes('cannot have'));
  o.refusals = 2;
  await o.field('LastName', world.lastName);
  await o.field('Address', `1 Kathang-isip ${t.NASTY}`);
  await t.press(page, 'form button[type=submit]');
  await page.waitForSelector('#learner-name');

  await o.field('GradeLevel', { label: 'Grade 7' });
  await t.quiet(page);
  t.is('fees of the level', await t.text(page, '#fees-total'), t.peso(20000.10 + 1500.05));
  await o.field('Section', { label: (await page.locator('[data-field=Section] option').allInnerTexts()).find(x => x.startsWith('Sample Narra')) });
  await o.field('Origin', { label: 'New to this school' });
  await o.shot('apply');
  await t.press(page, '#this-year button[type=submit]');
  await t.saved(page);
  t.is('status after applying', await page.getAttribute('#this-year [data-status]', 'data-status'), 'Applied');
  t.is('no enrol button before the fees', await page.locator('[data-step=Enrolled]').count(), 0);

  await t.press(page, '#list-guardian [data-add]');
  await o.field('Name', 'Kunwari Magulang');
  await o.field('Phone', '000-SAMPLE');
  await t.press(page, '#list-guardian button[type=submit]');
  await t.saved(page);
  t.ok('the guardian is listed', (await t.text(page, '#table-guardian')).includes('Kunwari Magulang'));

  await t.press(page, '#edit-details');
  await o.field('MiddleName', 'Halimbawa');
  await t.press(page, '#details button[type=submit]');
  await t.saved(page);
  t.is('the new middle name shows in the title', await t.text(page, '#learner-name'), `${world.lastName}, Subok H.`);
  await o.shot('learner');

  await page.reload();
  await page.waitForSelector('#learner-name');
  t.ok('a reload opens the same learner', (await t.text(page, '#learner-name')).includes(world.run));
  t.ok('an address with markup stays text', (await t.text(page, '#details')).includes(t.NASTY));
  await page.goBack();
  await page.waitForSelector('#search');
  t.ok('the back button goes to the list', await page.locator('#add-learner').count());
  await o.tab('Enrolment');
  await o.shot('enrolment');
  t.ok('the application waits', (await t.text(page, '#enrolments')).includes(world.run));
  await o.end();
}

async function cashier(world, t) {
  await chargeFees(world, t);
  await enrolNow(world, t);
  const o = await t.office('cashier');
  const { page } = o;
  const api = await t.signInToApi('sample-one', 'cashier');
  const learner = (await api.all('learner')).find(l => l.data.LastName === world.lastName).id;
  const statement = day => api.get(`/api/schools/learners/${learner}/statement?schoolYear=2027&asOf=${day}`);

  await t.spoil(page);
  await page.reload();
  await page.waitForSelector('#search');
  await page.fill('#search', world.lastName);
  await t.quiet(page);
  t.ok('a name with markup stays text', (await t.text(page, '#learners')).includes(t.NASTY));
  t.is('no picture came out of a name', await page.locator('#view img').count(), 0);
  await o.shot('find');
  await learnerRow(page, world.run).click();
  await page.waitForSelector('#family-owes');
  await t.quiet(page);
  t.is('owed before paying', await t.text(page, '#family-owes'), t.peso((await statement('2027-06-15')).familyOwes));
  t.is('owed is the two fees', await t.text(page, '#family-owes'), '₱21,500.15');

  const receipt = `SAMPLE-OR-${world.run}`;
  await payment(o, t, { amount: '2,000.555', paidOn: '2027-06-20', receiptNumber: receipt });
  t.ok('three decimals are refused', (await page.locator('.error:visible').allInnerTexts()).join().includes('amount such as'));
  t.is('a refused amount stays', await page.inputValue('[data-field=amount]'), '2,000.555');
  await o.field('amount', '2,000.35');
  await o.shot('pay');
  await t.press(page, '#working button[type=submit]');
  await t.saved(page);
  t.is('owed after paying', await t.text(page, '#family-owes'), '₱19,499.80');
  t.is('the server agrees', (await statement('2027-06-20')).familyOwes, 19499.8);

  await payment(o, t, { amount: '10', paidOn: '2027-06-21', receiptNumber: receipt });
  await page.waitForSelector('#receipt-used');
  t.ok('the used receipt is told', (await t.text(page, '#receipt-used')).includes('₱2,000.35 on 20 Jun 2027'));
  t.is('nothing was posted', (await statement('2027-06-21')).familyOwes, 19499.8);
  await o.shot('receipt-used');
  await t.press(page, '#post-anyway');
  await t.saved(page);
  t.is('posted on purpose', (await statement('2027-06-21')).familyOwes, 19489.8);

  await page.locator('#lines tr', { hasText: '21 Jun 2027' }).locator('[data-void]').click();
  await t.press(page, '#working button[type=submit]');
  t.ok('a void needs a reason', (await page.locator('.error:visible').allInnerTexts()).includes('Reason is needed.'));
  await o.field('voidedOn', '2027-06-22');
  await o.field('reason', `Typed twice ${t.NASTY}`);
  await t.press(page, '#working button[type=submit]');
  await t.saved(page);
  t.is('owed after the void', await t.text(page, '#family-owes'), '₱19,499.80');
  const now = await statement('2027-06-22');
  t.is('the server agrees after the void', now.familyOwes, 19499.8);
  t.is('one line per entry', await page.locator('#lines tbody tr').count(), now.lines.length);
  t.ok('the reason is text', (await t.text(page, '#lines')).includes(t.NASTY));
  t.is('dues shown', (await page.locator('#dues tbody td').allInnerTexts()).map(x => x.trim()), now.dues.filter(d => d.remaining > 0).map(d => t.peso(d.remaining)));
  await o.shot('account');
  await t.press(page, '#other');
  await o.field('Kind', { label: 'Discount for the family' });
  await o.field('Amount', '99.80');
  await o.field('EntryDate', '2027-06-22');
  await o.field('ReferenceNumber', `SAMPLE-D-${world.run}`);
  await o.field('Description', 'Sample discount');
  await o.shot('discount');
  await t.press(page, '#working button[type=submit]');
  await t.saved(page);
  t.is('owed after a discount', await t.text(page, '#family-owes'), '₱19,400.00');
  t.is('the server agrees after the discount', (await statement('2027-06-22')).familyOwes, 19400);
  await lostAnswer(o, t, statement);
  o.refusals = 1;
  await o.end();
}

async function payment(o, t, values) {
  await t.press(o.page, '#pay');
  for (const [name, value] of Object.entries(values)) await o.field(name, value);
  await t.press(o.page, '#working button[type=submit]');
}

// The server posts, the answer never arrives, and the cashier presses the button again.
async function lostAnswer(o, t, statement) {
  const { page } = o;
  let lost = 0;
  await page.route('**/payments', async route => {
    if (lost++) return route.continue();
    await route.fetch();
    return route.abort();
  });
  await payment(o, t, { amount: '100', paidOn: '2027-06-23' });
  t.ok('a lost answer is told', (await t.text(page, '#working .message')).includes('did not answer'));
  t.is('the amount is still there', await page.inputValue('[data-field=amount]'), '100');
  await t.press(page, '#working button[type=submit]');
  await t.saved(page);
  t.is('it is posted once', (await statement('2027-06-23')).familyOwes, 19300);
  await page.unroute('**/payments');
  o.log.console = o.log.console.filter(m => !m.includes('ERR_FAILED'));
}

async function chargeFees(world, t) {
  const o = await t.office('cashier');
  const { page } = o;
  await o.tab('Charge fees');
  await o.field('gradeLevel', { label: 'Grade 7' });
  await o.field('on', '2027-06-10');
  await t.press(page, '#view form button[type=submit]');
  await page.waitForSelector('#preview');
  const row = page.locator('#preview tbody tr', { hasText: world.lastName });
  t.is('fees in the preview', (await row.locator('td').allInnerTexts()).map(x => x.trim()), ['₱21,500.15', '₱0.00', '4']);
  await o.shot('charge');
  await t.press(page, '#charge');
  await page.waitForSelector('#result .done');
  await o.end();
}

async function enrolNow(world, t) {
  const o = await t.office('registrar');
  const { page } = o;
  await page.fill('#search', world.lastName);
  await learnerRow(page, world.run).click();
  await page.waitForSelector('[data-step=Enrolled]');
  await t.press(page, '[data-step=Enrolled]');
  await o.field('on', '2027-06-14');
  await o.shot('enrol');
  await t.press(page, '#this-year button[type=submit]');
  await t.saved(page);
  t.is('status after enrolling', await page.getAttribute('#this-year [data-status]', 'data-status'), 'Enrolled');
  await page.reload();
  await page.waitForSelector('#measurings button');
  await t.press(page, '#measurings button');
  await o.field('MeasuredOn', '2027-06-21');
  await o.field('WeightKg', '40.5');
  await o.field('HeightCm', '150');
  await t.press(page, '#measurings button[type=submit]');
  await page.waitForSelector('#measurings .done');
  t.ok('the measuring is listed', (await t.text(page, '#measurings table')).includes('40.5 kg'));
  await o.end();
}

module.exports = { registrar, cashier };
