// Labour paid twice, and retention and advances written past the commands. tests/access-helper.mjs says how to run this on a server.
import test from 'node:test';
import assert from 'node:assert/strict';
import { dated, id, isLive, make, manilaToday, oldDay, openBusiness } from './access-helper.mjs';
import { addDays } from '../web/shell/dates.mjs';
import { driver, taxSettings } from './books-helper.mjs';
import { signedProject } from './construction-helper.mjs';
import { addLabourDay, addWorker, completeProject, createEstimate, reverseCost } from '../web/parts/construction/commands.mjs';

const where = isLive ? 'on the server' : 'in the local store';
const today = manilaToday();
let opened;
const business = () => (opened ??= openBusiness());

/** A person with the commands, for what has to be there before the raw requests. */
async function by(role) {
  const store = await (await business()).storeOf(role);
  const does = driver(store, { date: today, user: store.user });
  return isLive ? does : { ...does, do: async (command, input) => { (await business()).storeOf(role); return does.do(command, input); } };
}

async function bound() {
  const at = await business();
  return { at, allowed: at.allowed.bind(at), refused: at.refused.bind(at) };
}

/** A contract of 224,000.00 in two items of 112,000.00, a tenth held back, with 15 percent in advance. */
const signed = async () => signedProject(await by('Supervisor'));
const ofProject = (project) => (Seq, data) => make('projectEntry', { Project: project, Seq, ...dated(today), Description: 'Test', ...data });
const PART = 112000;
function progress({ estimate, tax }, percents, before = 0, more = {}) {
  const Progress = percents.map(([Item, Percent, Base = PART, from = estimate]) => ({ Item, Percent, Base, Amount: (Base * Percent) / 100, Estimate: from }));
  return { Kind: 'Progress', Progress, GrossToDate: Progress.reduce((sum, line) => sum + line.Amount, 0), PreviousGross: before, RetentionRate: 0.1, VatRate: 0.12, TaxSetting: tax, Recovery: 0, ...more };
}

// The day rate of each worker, which a raw day of labour names.
const rateOf = new Map();
const labour = ({ project, worker, days = 1, place = 1, overtime, date = today, ...more }) => make('projectCost', {
  Project: project, Kind: 'Labour', ...dated(date), Description: 'Mason', Worker: worker, Qty: days, Unit: 'day', Rate: 600, DayRate: rateOf.get(worker), PaidFrom: 'Wages', ...(overtime && { Overtime: true }),
  TimeKey: `${worker}|${date}|${overtime ? 'Overtime' : 'Day'}`, Place: place, ...more,
});
async function newWorker() {
  const office = await by('Supervisor');
  const { id: worker } = await office.do(addWorker, { name: `Mason ${id().slice(0, 6)}`, trade: 'Mason', dayRate: 600, from: '2020-01-01' });
  rateOf.set(worker, (await office.store.list('workerRate', { where: { Worker: worker } }))[0].id);
  return worker;
}

test(`One worker is paid for one day only once, one after the other and at the same moment, ${where}`, async () => {
  const { at, allowed, refused } = await bound();
  const [{ project }, other, worker] = [await signed(), await signed(), await newWorker()];
  const engineer = 'Site engineer';
  await allowed(engineer, labour({ project, worker }));
  await refused(engineer, labour({ project, worker }));
  await refused(engineer, labour({ project, worker, place: 2 }), /one day/);
  await refused(engineer, labour({ project: other.project, worker, place: 2, days: 0.5 }), /one day/);
  await refused(engineer, labour({ project, worker, place: 1, TimeKey: undefined, Place: undefined }));
  await refused(engineer, labour({ project, worker, TimeKey: `${worker}|2020-01-01|Day` }));
  await refused(engineer, labour({ project, worker, overtime: true, days: 1, TimeKey: `${worker}|${today}|Day`, place: 2 }));

  const second = await newWorker();
  const answers = await Promise.all(Array.from({ length: 8 }, (_, index) => at.send(engineer, [labour({ project, worker: second, place: 1 + (index % 2) })])));
  assert.equal(answers.length, 8);
  assert.equal(answers.filter(({ status }) => status === 200).length, 1, JSON.stringify(answers));
});

test(`A day is shared by two projects, overtime is written once for a project, and a day taken back can be written again, ${where}`, async () => {
  const { allowed, refused } = await bound();
  const [{ project }, other, worker] = [await signed(), await signed(), await newWorker()];
  const engineer = await by('Site engineer');
  await engineer.do(addLabourDay, { project, rows: [{ worker, days: 0.5 }] });
  await engineer.do(addLabourDay, { project: other.project, rows: [{ worker, days: 0.5 }] });
  await assert.rejects(() => engineer.do(addLabourDay, { project, rows: [{ worker, days: 0.5 }] }), /more than one day/);
  await engineer.do(addLabourDay, { project, rows: [{ worker, days: 0.25, overtime: true }] });
  await assert.rejects(() => engineer.do(addLabourDay, { project, rows: [{ worker, days: 0.25, overtime: true }] }), /already/);
  await refused('Site engineer', labour({ project, worker, overtime: true, days: 0.25, place: 2 }), /already/);
  await allowed('Site engineer', labour({ project: other.project, worker, overtime: true, days: 0.25, place: 2 }));

  const again = await newWorker();
  const { ids: [cost] } = await engineer.do(addLabourDay, { project, rows: [{ worker: again }] });
  await engineer.do(reverseCost, { cost, reason: 'Was not here' });
  await engineer.do(addLabourDay, { project, rows: [{ worker: again, days: 0.5 }] });
  await assert.rejects(() => engineer.do(addLabourDay, { project, rows: [{ worker: again }] }), /more than one day/);
});

test(`A material does not hold the place of a worker's day, ${where}`, async () => {
  const { refused } = await bound();
  const [{ project }, worker] = [await signed(), await newWorker()];
  await refused('Site engineer', labour({ project, worker, Kind: 'Material' }), /labour/i);
  await refused('Site engineer', labour({ project, worker, Worker: undefined }), /labour/i);
});

test(`A cost has VAT to claim only at the rate and on the days of the tax setting it names, ${where}`, async () => {
  const { allowed, refused } = await bound();
  const day = oldDay();
  const steps = taxSettings([{ from: day, registered: false }, { from: addDays(day, 1) }, { from: addDays(day, 2) }]).slice(0, 2);
  const [none, registered] = steps.map((step) => step.id);
  await allowed('Owner', ...steps);
  const { project } = await signedProject(await by('Supervisor'), { terms: { retentionRate: 0.1, advanceRate: 0.15, startDate: day } });
  // 100 bags at 280.00 come to 28,000.00, of which 3,000.00 would be VAT.
  const cement = (date, more) => make('projectCost', { Project: project, Kind: 'Material', ...dated(date), Description: 'Cement', Qty: 100, Unit: 'bag', Rate: 280, PaidFrom: 'Payable', PriceIncludesVat: true, VatRate: 0.12, ...more });
  const engineer = 'Site engineer';
  for (const TaxSetting of [undefined, none, registered]) await refused(engineer, cement(day, { TaxSetting }), /not registered for VAT/);
  await refused(engineer, cement(addDays(day, 1), { TaxSetting: none }), /not registered for VAT/);
  await refused(engineer, cement(addDays(day, 1), { TaxSetting: registered, VatRate: 0.5 }), /not the one in force/);
  await allowed(engineer, cement(addDays(day, 1), { TaxSetting: registered }));
  await allowed(engineer, cement(day, { VatRate: 0 }));
});

test(`A Site engineer writes no billing, ${where}`, async () => {
  const { refused } = await bound();
  const job = await signed();
  const entry = ofProject(job.project);
  await refused('Site engineer', entry(2, { Kind: 'Advance', Advance: 1000 }));
  await refused('Site engineer', entry(2, progress(job, [[job.items[0], 10]])));
});

test(`Retention is held at the rate of the contract and released once, whole, when the work is done, ${where}`, async () => {
  const { allowed, refused } = await bound();
  const job = await signed();
  const entry = ofProject(job.project);
  const [a, b] = job.items;
  const keeper = 'Bookkeeper';
  for (const more of [{ RetentionRate: 0 }, { RetentionRate: undefined }, { RetentionRate: 0.05 }, { VatRate: 0 }]) await refused(keeper, entry(2, progress(job, [[a, 50]], 0, more)));
  await refused(keeper, entry(2, { Kind: 'Release', Release: 1 }));
  await allowed(keeper, entry(2, progress(job, [[a, 100], [b, 100]])));
  await refused(keeper, entry(3, { Kind: 'Release', Release: 22400 }), /completed/);
  await (await by('Supervisor')).do(completeProject, { project: job.project });
  await refused(keeper, entry(3, { Kind: 'Release', Release: 22401 }), /22400|whole/);
  await refused(keeper, entry(3, { Kind: 'Release', Release: 100 }), /whole/);
  await refused(keeper, entry(3, { Kind: 'Collection', Collected: 1, MethodKind: 'Cash', Release: 22400 }), /belong/);
  await allowed(keeper, entry(3, { Kind: 'Release', Release: 22400 }));
  await refused(keeper, entry(4, { Kind: 'Release', Release: 22400 }), /already/);
  await refused(keeper, entry(4, { Kind: 'Collection', Collected: 224000.01, MethodKind: 'Cash' }), /owed/);
});

test(`An advance stays within the work still to bill, and is taken back only as far as it was given, ${where}`, async () => {
  const { allowed, refused } = await bound();
  const job = await signed();
  const entry = ofProject(job.project);
  const [a, b] = job.items;
  const keeper = 'Bookkeeper';
  await refused(keeper, entry(2, { Kind: 'Advance', Advance: 224001 }), /above the contract/);
  await refused(keeper, entry(2, { Kind: 'Advance', Advance: -5 }), /below zero/);
  await allowed(keeper, entry(2, { Kind: 'Advance', Advance: 20000 }));
  await refused(keeper, entry(3, progress(job, [[a, 50]], 0, { Recovery: 20001 })), /left to recover/);
  await refused(keeper, entry(3, progress(job, [[a, 50]], 0, { Recovery: -1 })), /below zero/);
  await refused(keeper, entry(3, progress(job, [[a, 10]], 0, { Recovery: 15000 })), /after retention/);
  await allowed(keeper, entry(3, progress(job, [[a, 100], [b, 100]], 0, { Recovery: 20000 })));
  // Everything is billed, so a new advance could never be taken back.
  await refused(keeper, entry(4, { Kind: 'Advance', Advance: 50000 }), /still to bill/);
});

test(`Only the work items of the signed contract are billed, ${where}`, async () => {
  const { allowed, refused } = await bound();
  const job = await signed();
  const entry = ofProject(job.project);
  const engineer = await by('Site engineer');
  const draft = await engineer.do(createEstimate, { project: job.project, kind: 'Variation', items: [{ division: 'Masonry', description: 'Never agreed', unit: 'lot', qty: 1, material: 200000 }] });
  await refused('Bookkeeper', entry(2, progress(job, [[draft.items[0], 100, 224000, draft.id]])), /signed/);
  await refused('Bookkeeper', entry(2, progress(job, [[draft.items[0], 100, 224000]])), /signed/);
  await allowed('Bookkeeper', entry(2, progress(job, [[job.items[0], 100]])));
});

test(`Two people who post half a day of one worker at the same moment both get it in, ${where}`, async () => {
  const [{ project }, other, worker] = [await signed(), await signed(), await newWorker()];
  const [one, two] = [await by('Site engineer'), await by('Supervisor')];
  const half = (who, of) => who.do(addLabourDay, { project: of, rows: [{ worker, days: 0.5 }] });
  await Promise.all([half(one, project), half(two, other.project)]);
  const held = await one.store.list('projectCost', { where: { Worker: worker } });
  assert.deepEqual(held.map(({ data }) => data.Place).sort(), [1, 2]);
});
