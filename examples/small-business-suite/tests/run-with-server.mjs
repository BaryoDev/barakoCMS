#!/usr/bin/env node
// Runs every test that needs a real barakoCMS, one after the other, each on a server of its own with an empty database. Of the tests that
// `node --test tests/*.test.mjs` skips, none is left out: this program does not start when one is missing from the list below.
//
//   SUITE_SQL="docker exec -i <container> psql -U postgres" SUITE_CONNECTION="Host=127.0.0.1;Port=5432;Username=postgres;Password=..." \
//     node tests/run-with-server.mjs --dll <folder>/BarakoCMS.Suite.dll --before <folder of edition 0.3.17> \
//     --recent <folder of edition 0.3.33> [--only rush,pos-live] [--times 3]
//
// SUITE_SQL is a command that reads SQL and may make databases; it gets -d <database> behind it. SUITE_CONNECTION is how the server reaches the same
// PostgreSQL, without the database. A PostgreSQL as shipped takes 100 connections and the server may ask for as many, which rush.mjs with its 200
// clerks at once gets to: Maximum Pool Size=80 behind SUITE_CONNECTION keeps the server below it. BarakoCMS.Suite comes from
// `dotnet publish BarakoCMS.Suite`. The edition before may be 0.3.17 or an earlier one:
// `git worktree add /tmp/earlier <commit>`, and name /tmp/earlier/examples/small-business-suite.
// The recent edition is the last one that was in use, 0.3.33 of commit a5b76b8: the upgrade from there is tried too.
//
// --only takes parts of names, --times repeats each on a new server, --list shows the names, --logs says where the output goes, --port is 5480.
// The passwords are made for the run and go with it. The databases it makes are taken away again. It takes about two hours.
import { execFileSync, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdirSync, mkdtempSync, openSync, closeSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { prepareServer } from '../tools/compare-with-server.mjs';
import { PasswordFile, STAFF_DOMAIN, packageFor, setUpBusiness } from '../tools/setup-business.mjs';
import { ApiStore } from '../web/engine/api-store.mjs';
import { run } from '../web/engine/run.mjs';
import { addItem } from '../web/parts/inventory/commands.mjs';
import { today } from '../web/shell/dates.mjs';
import { serve } from './browser/server.mjs';

const SUITE = fileURLToPath(new URL('..', import.meta.url));
const read = (path) => readFileSync(join(SUITE, path), 'utf8');
const { values: flags } = parseArgs({ options: {
  dll: { type: 'string' }, before: { type: 'string' }, recent: { type: 'string' }, only: { type: 'string' }, times: { type: 'string', default: '1' }, list: { type: 'boolean' },
  logs: { type: 'string', default: join(tmpdir(), 'suite-with-server') }, port: { type: 'string', default: '5480' },
} });
const { SUITE_SQL, SUITE_CONNECTION } = process.env;
const url = `http://127.0.0.1:${flags.port}`;
const LONGEST = 70 * 60_000;

const EXAMPLE = read('deploy/staff.example.csv');
/** The names that tests/access-helper.mjs and tests/browser/construction-live.spec.mjs know. */
const EVERY_ROLE = 'Name,Position,SignIn\nOlga Sy,Owner,olga\nSergio Tan,Supervisor,sergio\nFe Cruz,Front desk,fe\nCarlo Lim,Cashier,carlo\nBerto Uy,Bookkeeper,berto\nSita Go,Site engineer,sita\n';

// What each test finds on its server: `install` is a package and nothing else, `kind` a business as tools/setup-business.mjs prepares it. Without
// either the test brings its own. `goods` is an item for sale. `allow` says which steps people may take on what they wrote themselves, when it is not what the package needs.
// Each test names what it needs at the top of its file.
const asAdmin = ({ password }) => ({ SUITE_SERVER: url, SUITE_USER: 'admin', SUITE_PASSWORD: password });
const asStaff = ({ people }) => ({ SUITE_SERVER: url, SUITE_PASSWORDS: people });
const inBrowser = ({ people }) => ({ SUITE_API: url, SUITE_PASSWORDS: people });
const upgraded = (given) => ({ ...asAdmin(given), SUITE_BEFORE: resolve(flags.before) });
const upgradedLately = (given) => ({ ...upgraded(given), SUITE_BEFORE: resolve(flags.recent) });
const offline = ({ people, password, front }) => ({ SUITE_URL: front, SUITE_API: url, SUITE_PASSWORDS: people, SUITE_ADMIN_PASSWORD: password });
const RUNS = [
  { file: 'compare-with-server.test.mjs', as: 'small package', allow: 'tests/fixtures/mini-self-transitions.json', env: ({ password }) => ({ SUITE_TEST_SERVER: url, SUITE_ADMIN_PASSWORD: password }) },
  { file: 'compare-with-server.test.mjs', as: 'probes', env: ({ password }) => ({ SUITE_PROBE_SERVER: url, SUITE_ADMIN_PASSWORD: password }) },
  { file: 'filters.test.mjs', kind: 'hotel', env: asAdmin },
  { file: 'books-month-race-server.test.mjs', kind: 'full', staff: EVERY_ROLE, env: asStaff },
  { file: 'books-race-server.test.mjs', kind: 'full', staff: EVERY_ROLE, env: asStaff },
  { file: 'books-access.test.mjs', kind: 'full', staff: EVERY_ROLE, env: asStaff },
  { file: 'books-upgrade-server.test.mjs', env: upgraded },
  { file: 'construction-access.test.mjs', kind: 'full', staff: EVERY_ROLE, env: asStaff },
  { file: 'construction-hidden-server.test.mjs', kind: 'full', staff: EVERY_ROLE, env: asStaff },
  { file: 'construction-race-server.test.mjs', kind: 'full', staff: EVERY_ROLE, env: asStaff },
  { file: 'construction-server.test.mjs', install: 'construction', env: asAdmin },
  { file: 'hotel-ledger-server.test.mjs', env: asAdmin },
  { file: 'hotel-races.server.test.mjs', env: asAdmin },
  { file: 'hotel-rules.test.mjs', kind: 'hotel', goods: { code: 'SOAP', name: 'Soap', unit: 'piece', price: 25, cost: 15, opening: { qty: 10 } }, env: ({ shared }) => ({ SUITE_SERVER: url, SUITE_CLERK: `carla@${STAFF_DOMAIN}`, SUITE_SUPERVISOR: `noel@${STAFF_DOMAIN}`, SUITE_STAFF_PASSWORD: shared }) },
  { file: 'inventory-access.test.mjs', env: asAdmin },
  { file: 'inventory-bills.test.mjs', as: 'VAT', env: (given) => ({ ...asAdmin(given), SUITE_VAT: 'yes' }) },
  { file: 'inventory-bills.test.mjs', as: 'no VAT', env: (given) => ({ ...asAdmin(given), SUITE_VAT: 'no' }) },
  { file: 'inventory-details-server.test.mjs', env: upgradedLately },
  { file: 'inventory-upgrade-server.test.mjs', as: 'VAT', env: (given) => ({ ...upgraded(given), SUITE_VAT: 'yes' }) },
  { file: 'inventory-upgrade-server.test.mjs', as: 'no VAT', env: (given) => ({ ...upgraded(given), SUITE_VAT: 'no' }) },
  { file: 'pay-in-parts-server.test.mjs', install: 'shop', env: asAdmin },
  { file: 'pos-guards-server.test.mjs', env: asAdmin },
  { file: 'pos-rooms-server.test.mjs', env: asAdmin },
  { file: 'pos-server.test.mjs', install: 'shop', env: asAdmin },
  { file: 'shop-ledger-server.test.mjs', install: 'shop', env: asAdmin },
  { file: 'setup-server.test.mjs', env: asAdmin },
  { file: 'upgrade-keeps-amounts-server.test.mjs', as: 'VAT', env: (given) => ({ ...upgraded(given), SUITE_VAT: 'yes' }) },
  { file: 'upgrade-keeps-amounts-server.test.mjs', as: 'no VAT', env: (given) => ({ ...upgraded(given), SUITE_VAT: 'no' }) },
  { file: 'upgrade-keeps-amounts-server.test.mjs', as: 'from the recent edition, VAT', env: (given) => ({ ...upgradedLately(given), SUITE_VAT: 'yes' }) },
  { file: 'upgrade-keeps-amounts-server.test.mjs', as: 'from the recent edition, no VAT', env: (given) => ({ ...upgradedLately(given), SUITE_VAT: 'no' }) },
  { file: 'browser/hotel-server.spec.mjs', kind: 'full', env: asStaff },
  { file: 'browser/hotel-server-day.spec.mjs', kind: 'full', env: asStaff },
  { file: 'browser/smaller-server.spec.mjs', as: 'shop', kind: 'shop', env: inBrowser },
  { file: 'browser/smaller-server.spec.mjs', as: 'hotel', kind: 'hotel', env: inBrowser },
  { file: 'browser/smaller-server.spec.mjs', as: 'construction', kind: 'construction', env: inBrowser },
  { file: 'browser/pos-live.spec.mjs', kind: 'shop', env: inBrowser },
  { file: 'browser/construction-live.spec.mjs', kind: 'construction', staff: EVERY_ROLE, env: inBrowser },
  { file: 'browser/late-shift-live.spec.mjs', kind: 'shop', env: inBrowser },
  { file: 'browser/inventory-old-phone.spec.mjs', env: upgraded },
  { file: 'browser/offline-live.spec.mjs', as: 'hotel', kind: 'hotel', env: offline },
  { file: 'browser/offline-live.spec.mjs', as: 'every part, and a database that stands still', kind: 'full', env: (given) => ({ ...offline(given), SUITE_SQL: `${SUITE_SQL} -d ${given.database}` }) },
  { file: '../tools/rush.mjs', as: 'clerk', args: ['--url', url], env: asAdmin },
  { file: '../tools/rush.mjs', as: 'owner', args: ['--url', url, '--as', 'owner', '--seed', '2'], env: asAdmin },
];
const nameOf = ({ file, as }) => `${file.split('/').pop()}${as ? ` (${as})` : ''}`;

/** Every test here that can use a server has to be in the list. */
function missing() {
  const files = ['', 'browser/'].flatMap((folder) => readdirSync(join(SUITE, 'tests', folder)).filter((name) => /\.(test|spec)\.mjs$/.test(name)).map((name) => `${folder}${name}`));
  const live = files.filter((file) => /SUITE_(SERVER|API|TEST_SERVER)|access-helper|hotel-live/.test(read(`tests/${file}`)));
  if (live.length < 20) throw new Error(`Only ${live.length} tests that need a server were found.`);
  return live.filter((file) => !RUNS.some((one) => one.file === file));
}

const sql = (command) => execFileSync('sh', ['-c', `${SUITE_SQL} -d postgres -X -q -v ON_ERROR_STOP=1`], { input: command, stdio: ['pipe', 'ignore', 'inherit'] });

async function startServer({ allow = 'package/dist/self-transitions.json' }, database, password, log) {
  const settings = Object.fromEntries(Object.entries(JSON.parse(read(allow))).flatMap(([type, steps]) => steps.map((step) => [`Lifecycle__AllowSelfTransition__${type}__${step}`, 'true'])));
  const out = openSync(log, 'w');
  const server = spawn('dotnet', [resolve(flags.dll)], {
    cwd: dirname(resolve(flags.dll)), stdio: ['ignore', out, out],
    env: {
      ...process.env, ...settings, ASPNETCORE_ENVIRONMENT: 'Development', ASPNETCORE_URLS: url, ConnectionStrings__DefaultConnection: `${SUITE_CONNECTION};Database=${database}`,
      JWT__Key: `${randomUUID()}${randomUUID()}`, InitialAdmin__Username: 'admin', InitialAdmin__Password: password, Auth__RequireEmailVerification: 'false', Auth__AcknowledgeUnverifiedRegistration: 'true',
      // As shipped a server takes 5 sign-ins in a quarter of an hour, and 5 new accounts an hour, from one address. Here every person has the same address.
      RateLimiting__Global__PermitLimit: '1000000', RateLimiting__Auth__PermitLimit: '1000000', RateLimiting__Refresh__PermitLimit: '1000000', RateLimiting__Registration__PermitLimit: '1000000',
      Serilog__MinimumLevel__Default: 'Warning',
    },
  });
  closeSync(out);
  const gone = new Promise((done) => { server.on('exit', done); server.on('error', done); });
  const stop = async () => {
    server.kill();
    await Promise.race([gone, new Promise((done) => { setTimeout(done, 20_000).unref(); })]);
    if (server.exitCode === null) server.kill('SIGKILL');
    await gone;
  };
  for (let second = 0; second < 90; second++) {
    if (server.exitCode !== null) break;
    if (await fetch(`${url}/health`).then((answer) => answer.ok, () => false)) return { stop, isUp: () => server.exitCode === null && server.signalCode === null };
    await new Promise((done) => { setTimeout(done, 1000); });
  }
  await stop();
  throw new Error(`The server did not start. Look in ${log}`);
}

/** The client and the server at one address, with work without internet switched on, as deploy/ has them. */
async function together() {
  const files = await serve({ extra: { '/config.json': JSON.stringify({ baseUrl: '/', staffDomain: STAFF_DOMAIN, offline: true }) } });
  const front = http.createServer((request, response) => {
    const to = new URL(request.url, /^\/(api|health)/.test(request.url) ? url : files.url);
    const onward = http.request(to, { method: request.method, headers: { ...request.headers, host: to.host } }, (answer) => { response.writeHead(answer.statusCode, answer.headers); answer.pipe(response); });
    onward.on('error', () => response.destroy());
    request.pipe(onward);
  });
  await new Promise((done) => { front.listen(0, '127.0.0.1', done); });
  return { url: `http://127.0.0.1:${front.address().port}`, close: async () => { front.closeAllConnections(); front.close(); await files.close(); } };
}

async function prepare({ kind, install, goods, staff = EXAMPLE }, { password, people }) {
  if (install) await prepareServer({ baseUrl: url, packageDocument: packageFor(install), roles: [], password });
  if (!kind) return;
  const roles = Object.keys(packageFor(kind).roles);
  const [head, ...rows] = staff.trim().split('\n');
  const file = new PasswordFile(people);
  const plan = {
    server: url, kind, admin: 'admin', password, vat: true, from: `${new Date().getFullYear() - 1}-01-01`, business: { Name: 'Example Inn' },
    rooms: ['hotel', 'full'].includes(kind) ? read('deploy/rooms.example.csv') : null, staff: [head, ...rows.filter((row) => roles.includes(row.split(',')[1]))].join('\n'), passwords: () => file,
  };
  const packageDocument = await setUpBusiness(plan, () => {});
  if (!goods) return;
  const supervisor = new ApiStore({ baseUrl: url, packageDocument });
  await supervisor.login(`noel@${STAFF_DOMAIN}`, file.for('noel'));
  await run(supervisor, addItem, goods, { now: new Date(), businessDate: today(), user: supervisor.user, id: randomUUID });
}

function start({ file, args = [], env }, given, log) {
  const isTest = file.endsWith('.test.mjs');
  const out = openSync(log, 'w');
  const child = spawn(process.execPath, [...(isTest ? ['--test', '--test-reporter=tap'] : []), join('tests', file), ...args], { cwd: SUITE, env: { ...process.env, SUITE_SQL: '', ...env(given) }, stdio: ['ignore', out, out] });
  closeSync(out);
  const tooLong = setTimeout(() => child.kill(), LONGEST);
  running = child;
  return new Promise((done) => { child.on('exit', (code, signal) => { clearTimeout(tooLong); done(code ?? signal); }); });
}

/** Ctrl+C ends the test that runs, and then the server stops and its database goes, as after any test. */
let running = null;
let isStopped = false;
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => { isStopped = true; running?.kill(); });

const LINE = /^ *(ok|not ok|FAILED|FAIL|skip)\b(?: \d+ -)? *(.*)$/;
const SCENE = /^(.+): \d+ of \d+ got through/;
const DIFFERENCE = /^DIFFERENCE \(.*?\) (.*)$/;
/** What ran and what was skipped, by name. A test file writes TAP, a browser check one line for each, and rush.mjs its scenes. */
function outcome(text) {
  const [scenes, ran, skipped, failed] = [new Set(), [], [], []];
  for (const line of text.split('\n')) {
    if (SCENE.test(line)) scenes.add(SCENE.exec(line)[1]);
    if (DIFFERENCE.test(line)) failed.push(DIFFERENCE.exec(line)[1]);
    const [, how, rest] = LINE.exec(line) ?? [];
    if (!how) continue;
    const name = rest.replace(/ # SKIP.*| \([\d.]+ s\)$/, '');
    if (how === 'skip' || rest.includes('# SKIP')) skipped.push(name);
    else (how === 'ok' ? ran : failed).push(name);
  }
  return { ran: [...scenes, ...ran], skipped, failed };
}

async function runOne(one, folder, number) {
  const name = nameOf(one);
  const label = `${String(number).padStart(2, '0')}-${name.replace(/[^\w.]+/g, '-')}`;
  const [log, serverLog, people] = [join(flags.logs, `${label}.log`), join(flags.logs, `${label}.server.log`), join(folder, `${number}.csv`)];
  const [password, shared, database] = [`Aa1-${randomUUID()}`, `Bb2-${randomUUID()}`, `suite_run_${process.pid}_${number}`];
  const names = (one.staff ?? EXAMPLE).trim().split('\n').slice(1).map((row) => row.split(',')[2]);
  writeFileSync(people, `SignIn,Password\n${names.map((who) => `${who},${shared}\n`).join('')}`, { mode: 0o600 });
  sql(`create database ${database}`);
  let server;
  let front;
  try {
    server = await startServer(one, database, password, serverLog);
    await prepare(one, { password, people });
    front = await together();
    const began = Date.now();
    const code = await start(one, { password, people, shared, database, front: front.url }, log);
    const seconds = Math.round((Date.now() - began) / 1000);
    const isUp = server.isUp();
    return { name, file: one.file, code: isUp ? code : 'the server is gone', seconds, log, ...outcome(readFileSync(log, 'utf8')) };
  } catch (error) {
    return { name, file: one.file, code: `not run: ${error.message}`, seconds: 0, log: serverLog, ran: [], skipped: [], failed: [] };
  } finally {
    await front?.close();
    await server?.stop();
    sql(`drop database if exists ${database} with (force)`);
  }
}

const row = ({ name, code, seconds, ran, skipped, failed }) => `| ${name} | ${code === 0 ? 'passed' : `FAILED (${code})`} | ${ran.length} | ${failed.length} | ${skipped.length} | ${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')} |`;

async function main() {
  const wanted = flags.only?.split(',') ?? [''];
  const chosen = RUNS.filter((one) => wanted.some((part) => nameOf(one).includes(part)));
  if (flags.list) return console.log(chosen.map(nameOf).join('\n'));
  const left = missing();
  if (left.length > 0) throw new Error(`These tests can use a server and are not in the list: ${left.join(', ')}`);
  if (!flags.dll || !flags.before || !flags.recent || !SUITE_SQL || !SUITE_CONNECTION) throw new Error('Say --dll, --before and --recent, and set SUITE_SQL and SUITE_CONNECTION. The top of this file says what they are.');
  if (await fetch(`${url}/health`).then(() => true, () => false)) throw new Error(`Something answers at ${url} already. Name another --port.`);
  mkdirSync(flags.logs, { recursive: true });
  const folder = mkdtempSync(join(tmpdir(), 'suite-people-'));
  const results = [];
  console.log(`Package ${packageFor('full').package.version}, output in ${flags.logs}\n\n| Test | Result | Ran | Failed | Skipped | Time |\n| :--- | :--- | ---: | ---: | ---: | ---: |`);
  try {
    for (const one of chosen) {
      for (let time = 0; time < Number(flags.times) && !isStopped; time++) {
        results.push(await runOne(one, folder, results.length + 1));
        console.log(row(results.at(-1)));
      }
    }
  } finally {
    rmSync(folder, { recursive: true, force: true });
  }
  report(results);
}

/** A test skipped on one server has to run on another one: a file is in the list twice for that. */
function report(results) {
  const did = new Set(results.flatMap(({ file, ran, failed }) => [...ran, ...failed].map((name) => `${file}: ${name}`)));
  const never = [...new Set(results.flatMap(({ file, skipped }) => skipped.map((name) => `${file}: ${name}`)))].filter((name) => !did.has(name));
  const failures = results.filter(({ code }) => code !== 0);
  for (const { name, failed, log } of failures) console.log(`\n${name}: ${failed.join('; ') || 'no check says so by name'}\n  ${log}`);
  if (!flags.only) console.log(never.length > 0 ? `\nSkipped on every server:\n  ${never.join('\n  ')}` : '\nEvery test ran on a server.');
  console.log(`${results.length} runs, ${failures.length} failed, ${Math.round(results.reduce((sum, { seconds }) => sum + seconds, 0) / 60)} minutes of tests.`);
  process.exitCode = failures.length > 0 || (!flags.only && never.length > 0) || isStopped ? 1 : 0;
}

await main();
