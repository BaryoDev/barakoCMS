#!/usr/bin/env node
// Prepares a server for one business: installs the package, makes the starter entries, and gives the staff accounts.
// It asks for what is missing. Run it again at any time: what is there stays as it is, and only what is new is added.
//
//   node tools/setup-business.mjs
//   node tools/setup-business.mjs --server http://127.0.0.1:5005 --kind hotel --name "Example Inn" --vat yes \
//        --rooms rooms.csv --staff staff.csv --passwords ~/suite-passwords.csv
//   node tools/setup-business.mjs --server ... --new-password maria      a new password for somebody who forgot theirs
//
//   --server      the server, best reached from the same computer
//   --kind        hotel, shop, construction or full
//   --name        the business as it appears on prints; also --address, --phone, --tin
//   --vat         yes or no: is the business VAT registered
//   --rooms       CSV: Code, Type, Floor, Use, Guests, Price, WithBreakfast, ExtraBed, ExtraBreakfast   (deploy/rooms.example.csv)
//   --staff       CSV: Name, Position, SignIn                                                           (deploy/staff.example.csv)
//   --passwords   CSV outside this repository: SignIn, Password. New passwords are added to it.
//   --admin       the administrator's sign-in name, admin when left out. The password is asked for, or read from
//                 the variable SUITE_ADMIN_PASSWORD. It is never taken from the command line, printed or stored.
//   --upgrade     bring the package on the server to the edition in this folder. It never removes anything. Take a backup first.
//   --replace     with --upgrade: put the new edition also in the place of what was changed by hand on the server
//   --yes         ask nothing: stop when something is missing

import { randomInt, randomUUID } from 'node:crypto';
import { appendFileSync, chmodSync, existsSync, mkdirSync, readFileSync, realpathSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { dirname, join, relative, resolve } from 'node:path';
import { createInterface } from 'node:readline/promises';
import { Writable } from 'node:stream';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { ApiStore } from '../web/engine/api-store.mjs';
import { ACCOUNTS } from '../web/parts/books/chart.mjs';
import { UpgradeStopped, upgradePackage } from './upgrade-package.mjs';
import { readCsv } from '../web/parts/hotel/screens/csv-read.mjs';

const REPOSITORY = fileURLToPath(new URL('../../../', import.meta.url));
export const STAFF_DOMAIN = 'staff.invalid';
// Office is how a business with every line is stored: the menu then shows every part.
export const KINDS = { hotel: 'Hotel', shop: 'Shop', construction: 'Construction', full: 'Office' };
const METHODS = [['Cash', 'Cash'], ['Card', 'Card', true], ['Cheque', 'Cheque'], ['E-wallet', 'EWallet', true], ['Bank transfer', 'BankTransfer', true], ['Charge to account', 'OnCredit'], ['From deposit', 'FromDeposit']];
const HOTEL_ONLY = ['FromDeposit'];

/** A mistake in what was asked for: shown as one line, without a trace. */
export class SetupError extends Error {}

export const packageFor = (kind) => JSON.parse(readFileSync(new URL(`../package/dist/${kind}.json`, import.meta.url), 'utf8'));

// Reading the files

export function readTable(text, columns, required) {
  const [head = [], ...lines] = readCsv(text);
  const at = columns.map((name) => head.findIndex((cell) => cell.trim().toLowerCase() === name.toLowerCase()));
  const missing = required.filter((name) => at[columns.indexOf(name)] === -1);
  if (missing.length > 0) throw new SetupError(`The first line has no column ${missing.join(' or ')}.`);
  return lines.map((cells, index) => ({ cells, line: index + 2 })).filter(({ cells }) => cells.some((cell) => cell.trim() !== '')).map(({ cells, line }) => {
    const row = Object.fromEntries(columns.map((name, i) => [name, (cells[at[i]] ?? '').trim()]));
    const empty = required.filter((name) => row[name] === '');
    if (empty.length > 0) throw new SetupError(`Line ${line} has no ${empty.join(' and no ')}.`);
    return { ...row, line };
  });
}

const amount = (row, name) => {
  if (row[name] === '') return undefined;
  const value = Number(row[name].replaceAll(',', ''));
  if (!Number.isFinite(value) || value < 0) throw new SetupError(`Line ${row.line}: ${name} is '${row[name]}', which is not an amount.`);
  return value;
};

const once = (rows, name) => {
  const seen = new Map();
  for (const row of rows) {
    const key = row[name].toLowerCase();
    if (seen.has(key)) throw new SetupError(`Line ${row.line} repeats the ${name} of line ${seen.get(key)}: ${row[name]}.`);
    seen.set(key, row.line);
  }
  return rows;
};

/** The rooms of the file, and one room type with one price for each different type in it. */
export function readRooms(text) {
  const columns = ['Code', 'Type', 'Floor', 'Use', 'Guests', 'Price', 'WithBreakfast', 'ExtraBed', 'ExtraBreakfast'];
  const rooms = once(readTable(text, columns, ['Code', 'Type']), 'Code');
  const types = new Map();
  for (const row of rooms) {
    const use = row.Use === '' ? 'Guest' : row.Use[0].toUpperCase() + row.Use.slice(1).toLowerCase();
    if (!['Guest', 'Function'].includes(use)) throw new SetupError(`Line ${row.line}: Use must be Guest or Function.`);
    const type = { Name: row.Type, Use: use, Capacity: amount(row, 'Guests'), Price: amount(row, 'Price'), WithBreakfast: amount(row, 'WithBreakfast'), ExtraBed: amount(row, 'ExtraBed'), ExtraBreakfast: amount(row, 'ExtraBreakfast') };
    const known = types.get(row.Type.toLowerCase());
    if (!known) types.set(row.Type.toLowerCase(), type);
    else for (const [name, value] of Object.entries(type)) if (name !== 'Name' && (name !== 'Use' || row.Use !== '') && value !== undefined) {
      if (known[name] !== undefined && known[name] !== value) throw new SetupError(`Line ${row.line}: ${name} of the type ${row.Type} differs from an earlier line. One type has one price; give the other rooms a type of their own.`);
      known[name] = value;
    }
  }
  return { rooms: rooms.map(({ Code, Type, Floor }) => ({ Code, Type, Floor })), types: [...types.values()] };
}

export function readStaff(text, roles) {
  const rows = readTable(text, ['Name', 'Position', 'SignIn'], ['Name', 'Position']);
  const staff = rows.map((row) => {
    const role = roles.find((name) => name.toLowerCase() === row.Position.toLowerCase());
    if (!role) throw new SetupError(`Line ${row.line}: '${row.Position}' is not a position. Use one of ${roles.join(', ')}.`);
    if (row.SignIn !== '' && !/^[a-z0-9._-]+(@[a-z0-9.-]+)?$/i.test(row.SignIn)) throw new SetupError(`Line ${row.line}: the sign-in name '${row.SignIn}' may hold letters, digits, dots and dashes, or be an e-mail address.`);
    return { ...row, Position: role };
  });
  once(staff.filter((row) => row.SignIn !== ''), 'SignIn');
  return once(staff, 'Name').map(({ Name, Position, SignIn }) => ({ Name, Position, SignIn: SignIn.toLowerCase() }));
}

// Passwords of the staff

const LETTERS = 'abcdefghjkmnpqrstuvwxyz';
const DIGITS = '23456789';
const some = (from, count) => Array.from({ length: count }, () => from[randomInt(from.length)]).join('');

/** Easy to read out and to type on a phone, and still about 75 bits. */
export const makePassword = () => `${some(LETTERS, 1).toUpperCase()}${some(LETTERS, 4)}-${some(LETTERS, 5)}-${some(DIGITS, 4)}-${some(LETTERS, 4)}`;

/** The file the passwords are handed out from. It is only made when a password is needed, and only its owner can read it. */
export class PasswordFile {
  #path;
  #known = new Map();

  constructor(path) {
    this.#path = resolve(path);
    const folder = existingFolder(dirname(this.#path));
    const inside = relative(realpathSync(REPOSITORY), join(realpathSync(folder), relative(folder, this.#path)));
    if (!inside.startsWith('..')) throw new SetupError(`The passwords file must be outside this repository, and ${this.#path} is in it.`);
    if (!existsSync(this.#path)) return;
    for (const { SignIn, Password } of readTable(readFileSync(this.#path, 'utf8'), ['SignIn', 'Password'], ['SignIn', 'Password'])) this.#known.set(SignIn.toLowerCase(), Password);
  }

  get path() { return this.#path; }

  for(signIn, { fresh = false } = {}) {
    if (!fresh && this.#known.has(signIn)) return this.#known.get(signIn);
    const password = makePassword();
    if (!existsSync(this.#path)) {
      mkdirSync(dirname(this.#path), { recursive: true, mode: 0o700 });
      writeFileSync(this.#path, 'SignIn,Password\n', { mode: 0o600 });
    }
    chmodSync(this.#path, 0o600);
    appendFileSync(this.#path, `${signIn},${password}\n`);
    this.#known.set(signIn, password);
    return password;
  }
}

function existingFolder(folder) {
  return existsSync(folder) ? folder : existingFolder(dirname(folder));
}

// The server

export class Server {
  #baseUrl;
  #token;

  constructor(baseUrl, token = null) {
    this.#baseUrl = baseUrl;
    this.#token = token;
  }

  async call(method, path, body, headers = {}) {
    let response;
    try {
      response = await fetch(this.#baseUrl + path, {
        method, body: body && JSON.stringify(body), headers: { accept: 'application/json', ...headers, ...(body && { 'content-type': 'application/json' }), ...(this.#token && { authorization: `Bearer ${this.#token}` }) },
      });
    } catch (cause) {
      throw new SetupError(`${this.#baseUrl} did not answer (${cause.cause?.code ?? cause.message}). Is the server running?`);
    }
    const text = await response.text();
    if (response.ok) return text ? JSON.parse(text) : null;
    throw new SetupError(`${method} ${path} was refused with ${response.status}. ${reason(text)}`.trim());
  }

  async signIn(username, password) {
    const answer = await this.call('POST', '/api/auth/login', { username, password });
    if (!answer.token) throw new SetupError(`The account ${username} asks for a second step to sign in, which this tool cannot do.`);
    return new Server(this.#baseUrl, answer.token);
  }
}

function reason(text) {
  try {
    const problem = JSON.parse(text);
    const { plan } = problem;
    const planned = plan ? [plan, ...(plan.sections ?? [])].flatMap((part) => [part.errors, part.refusals, part.conflicts]).flat().filter(Boolean) : [];
    return [...(problem.errors ?? []).map((error) => error.reason ?? error), ...planned].filter(Boolean).join(' ') || problem.detail || problem.title || '';
  } catch {
    return text.slice(0, 200);
  }
}

async function installPackage(server, packageDocument, { upgrade, replace }, tell) {
  const { name, version, title } = packageDocument.package;
  const plan = await server.call('POST', '/api/config/packages/plan', { document: packageDocument });
  const { state, hash } = plan.package;
  if (state === 'same') return tell('kept', `The package ${name} ${version}`);
  if (state === 'other-package') throw new SetupError('The server already runs another package. Nothing was changed.');
  if (state === 'none') {
    await server.call('POST', '/api/config/packages/install', { document: packageDocument, expectHash: hash });
    return tell('added', `The package ${name} ${version}: ${title}`);
  }
  const newer = state === 'other-version' && plan.upgrade?.direction === 'upgrade';
  if (!upgrade || !newer) return tell('differs', newer ? `The server runs ${name} ${plan.upgrade.fromVersion}, and this folder has ${version}. Take a backup, then run this again with --upgrade.` : `The server runs another edition of ${name} than this folder has, and it cannot be upgraded to this one.`);
  await upgradePackage(server, packageDocument, plan, { replace, tell: (text) => tell('added', text) });
  tell('added', `The package ${name} ${version}, in place of ${plan.upgrade.fromVersion}`);
}

/** Adds the rows whose key is not there yet, and gives the ids by key. What is there is left as people changed it. */
async function fill(store, type, key, rows, tell) {
  const keyOf = typeof key === 'function' ? key : (data) => String(data[key]).toLowerCase();
  const known = new Map((await store.list(type)).map((entry) => [keyOf(entry.data), entry.id]));
  const steps = rows.filter((row) => !known.has(keyOf(row))).map((data) => ({ op: 'create', contentType: type, id: randomUUID(), data }));
  for (let from = 0; from < steps.length; from += 100) await store.batch(steps.slice(from, from + 100), { key: randomUUID() });
  for (const step of steps) known.set(keyOf(step.data), step.id);
  const title = store.definition(type).displayName;
  if (steps.length > 0) tell('added', `${title}: ${steps.length}`);
  if (rows.length > steps.length) tell('kept', `${title}: ${rows.length - steps.length}`);
  return known;
}

/** One of its kind, made only when there is none at all. */
const fillOne = (store, type, data, tell) => fill(store, type, () => 'one', [data], tell);

async function starterData(store, has, plan, tell) {
  const { business, vat, kind, rooms } = plan;
  await fillOne(store, 'business', { ...business, Kind: KINDS[kind], ...(has('room') && { CheckInTime: '14:00', CheckOutTime: '12:00' }) }, tell);
  await fillOne(store, 'taxSetting', { EffectiveFrom: plan.from, VatRegistered: vat, VatRate: 0.12, PricesIncludeVat: true, SeniorRate: 0.2, PwdRate: 0.2, ServiceRate: 0, RoomShare: 'OwnShare' }, tell);
  const methods = METHODS.filter(([, Kind]) => has('room') || !HOTEL_ONLY.includes(Kind));
  await fill(store, 'payMethod', 'Name', methods.map(([Name, Kind, NeedsReference = false], index) => ({ Name, Kind, NeedsReference, Sort: index + 1 })), tell);
  if (has('account')) await fill(store, 'account', 'Code', ACCOUNTS.map((account) => ({ ...account })), tell);
  if (has('location')) {
    const places = await fillOne(store, 'location', { Name: 'Store', Kind: 'Store' }, tell);
    const Location = places.get('one');
    if (has('stockSetting')) await fillOne(store, 'stockSetting', { BelowZero: 'Warn', Location }, tell);
    if (has('shopSetting')) await fillOne(store, 'shopSetting', { Location, BasicRate: 0.05, BasicWeeklyCap: 2500, BasicKinds: 4, OverCredit: 'Approve', CreditDays: 15 }, tell);
  }
  if (rooms) await fillRooms(store, rooms, tell);
}

async function fillRooms(store, { rooms, types }, tell) {
  const typeIds = await fill(store, 'roomType', 'Name', types.map(({ Name, Use, Capacity }, Sort) => ({ Name, Use, Capacity, Sort })), tell);
  const typeId = (name) => typeIds.get(name.toLowerCase());
  await fill(store, 'room', 'Code', rooms.map(({ Code, Type, Floor }, Sort) => ({ Code, RoomType: typeId(Type), Floor, Sort, Inactive: false })), tell);
  const priced = types.filter((type) => type.Price !== undefined);
  await fill(store, 'roomRate', (data) => data.RoomType, priced.map(({ Name, Price, WithBreakfast, ExtraBed, ExtraBreakfast }) => ({
    RoomType: typeId(Name), Name: 'Normal price', RoomOnly: Price, WithBreakfast, ExtraBed, ExtraBreakfast, DefaultFor: typeId(Name), Inactive: false,
  })), tell);
}

const emailOf = (signIn) => (signIn.includes('@') ? signIn : `${signIn}@${STAFF_DOMAIN}`);

/** An account counts as finished when the staff entry names it, so a run that was cut short is picked up where it stopped. */
async function staffAccounts(server, store, staff, passwords, tell) {
  const entries = new Map((await store.list('staff')).map((entry) => [entry.data.Name.toLowerCase(), entry]));
  const roles = await server.call('GET', '/api/tenants/members/roles');
  const roleId = (name) => (roles.items ?? roles).find((role) => role.name === name)?.id;
  for (const { Name, Position, SignIn } of staff) {
    const entry = entries.get(Name.toLowerCase());
    if (entry && (SignIn === '' || entry.data.UserId)) {
      tell('kept', `${Name}, ${entry.data.Position ?? Position}`);
      continue;
    }
    const UserId = SignIn === '' ? undefined : await makeAccount(server, { Name, SignIn, roleId: roleId(Position) }, passwords());
    if (entry) await store.update(entry.id, { ...entry.data, UserId });
    else await store.batch([{ op: 'create', contentType: 'staff', id: randomUUID(), data: { Name, Position, UserId } }], { key: randomUUID() });
    tell('added', `${Name}, ${Position}${UserId ? `, signs in as ${SignIn}` : ''}`);
  }
}

async function makeAccount(server, { Name, SignIn, roleId }, passwords) {
  if (!roleId) throw new SetupError(`The server has no role for ${Name}.`);
  const email = emailOf(SignIn);
  const { userId } = await server.call('POST', '/api/tenants/members', { email, roleIds: [roleId] });
  const password = passwords.for(SignIn);
  await server.call('POST', `/api/users/${userId}/password`, { newPassword: password });
  const person = await server.signIn(email, password);
  await person.call('PUT', '/api/me/profile', { displayName: Name });
  return userId;
}

export async function newPassword(server, signIn, passwords) {
  const members = await server.call('GET', '/api/tenants/members?pageSize=100');
  const member = (members.items ?? members).find((candidate) => candidate.email?.toLowerCase() === emailOf(signIn));
  if (!member) throw new SetupError(`Nobody signs in as ${signIn}.`);
  await server.call('POST', `/api/users/${member.userId}/password`, { newPassword: passwords.for(signIn, { fresh: true }) });
}

/** The settings a server needs so that whoever wrote an entry may also void or close it. They cannot be set over the network. */
export function lifecycleSettings(packageDocument) {
  const lines = readFileSync(new URL('../package/dist/self-transitions.example.txt', import.meta.url), 'utf8').trim().split('\n');
  return lines.filter((line) => packageDocument.contentTypes[line.split('__')[2]]);
}

/** Does all of it. tell(what, text) hears what was added, what was kept, and when the package of the server differs from the one here. */
export async function setUpBusiness(plan, tell) {
  const packageDocument = packageFor(plan.kind);
  const staff = plan.staff ? readStaff(plan.staff, Object.keys(packageDocument.roles)) : [];
  const rooms = plan.rooms ? readRooms(plan.rooms) : null;
  const has = (type) => packageDocument.contentTypes[type] !== undefined;
  if (rooms && !has('room')) throw new SetupError(`A ${plan.kind} has no rooms. Leave the rooms file out.`);

  const server = await new Server(plan.server).signIn(plan.admin, plan.password);
  await installPackage(server, packageDocument, plan, tell);
  const store = new ApiStore({ baseUrl: plan.server, packageDocument });
  await store.login(plan.admin, plan.password);
  await starterData(store, has, { ...plan, rooms }, tell);
  await staffAccounts(server, store, staff, plan.passwords, tell);
  return packageDocument;
}

// Asking

/** Questions on the terminal. What is typed for a password is not shown. */
export function asker() {
  let quiet = false;
  const output = new Writable({ write: (chunk, encoding, done) => { if (!quiet) process.stdout.write(chunk); done(); } });
  const lines = createInterface({ input: process.stdin, output, terminal: true });
  return {
    close: () => lines.close(),
    ask: async (question, fallback = '') => (await lines.question(`${question}${fallback && ` [${fallback}]`}: `)).trim() || fallback,
    hidden: async (question) => {
      process.stdout.write(`${question}: `);
      quiet = true;
      const answer = await lines.question('');
      quiet = false;
      process.stdout.write('\n');
      return answer;
    },
  };
}

const OPTIONS = Object.fromEntries(['server', 'kind', 'name', 'address', 'phone', 'tin', 'vat', 'rooms', 'staff', 'passwords', 'admin', 'new-password'].map((name) => [name, { type: 'string' }]));

async function gather(values, questions) {
  const need = async (name, question, fallback) => {
    if (values[name] !== undefined) return values[name];
    if (!questions) throw new SetupError(`--${name} is missing.`);
    return questions.ask(question, fallback);
  };
  const may = async (name, question) => values[name] ?? (questions ? await questions.ask(`${question} (Enter to leave it out)`) : '');
  const oneOf = (value, allowed, name) => {
    if (!allowed.includes(value.toLowerCase())) throw new SetupError(`--${name} must be ${allowed.join(', ')}.`);
    return value.toLowerCase();
  };

  const server = new URL(await need('server', 'Address of the server', 'http://127.0.0.1:5005')).href.replace(/\/$/, '');
  const plan = { server, admin: values.admin ?? 'admin', upgrade: values.upgrade, replace: values.replace };
  if (values['new-password'] === undefined) Object.assign(plan, await gatherBusiness({ need, may, oneOf }));
  const path = values.passwords ?? join(homedir(), 'suite-passwords.csv');
  let passwords;
  plan.passwords = () => (passwords ??= new PasswordFile(path));
  // Read now, so that a path that is not allowed is refused before anything is changed.
  plan.passwords();
  plan.password = process.env.SUITE_ADMIN_PASSWORD ?? (questions ? await questions.hidden(`Password of ${plan.admin}`) : undefined);
  if (!plan.password) throw new SetupError('The password of the administrator is missing. Put it in the variable SUITE_ADMIN_PASSWORD.');
  return plan;
}

async function gatherBusiness({ need, may, oneOf }) {
  const kind = oneOf(await need('kind', 'Kind of business: hotel, shop, construction or full', 'hotel'), Object.keys(KINDS), 'kind');
  const Name = (await need('name', 'Name of the business, as it appears on prints')).trim();
  if (Name === '') throw new SetupError('The business needs a name.');
  const [Address, Phone, TaxId] = [await may('address', 'Address'), await may('phone', 'Phone'), await may('tin', 'TIN')].map((text) => text || undefined);
  const vat = oneOf(await need('vat', 'VAT registered: yes or no'), ['yes', 'no'], 'vat') === 'yes';
  const rooms = ['hotel', 'full'].includes(kind) ? await may('rooms', 'CSV file with the rooms') : null;
  const staff = await may('staff', 'CSV file with the staff');
  const read = (path) => {
    if (!path) return null;
    if (!existsSync(path)) throw new SetupError(`There is no file ${resolve(path)}.`);
    return readFileSync(path, 'utf8');
  };
  return { kind, business: { Name, Address, Phone, TaxId }, vat, rooms: read(rooms), staff: read(staff), from: `${new Date().getFullYear() - 1}-01-01` };
}

async function main() {
  const { values: flags } = parseArgs({ options: { ...OPTIONS, yes: { type: 'boolean' }, upgrade: { type: 'boolean' }, replace: { type: 'boolean' }, help: { type: 'boolean', short: 'h' } } });
  if (flags.help) {
    const text = readFileSync(fileURLToPath(import.meta.url), 'utf8').split('\n').slice(1);
    console.log(text.slice(0, text.findIndex((line) => !line.startsWith('//'))).map((line) => line.slice(3)).join('\n'));
    return;
  }
  const questions = flags.yes || !process.stdin.isTTY ? null : asker();
  try {
    const plan = await gather(flags, questions);
    if (flags['new-password'] !== undefined) {
      await newPassword(await new Server(plan.server).signIn(plan.admin, plan.password), flags['new-password'].toLowerCase(), plan.passwords());
      console.log(`A new password for ${flags['new-password']} is the last line of ${plan.passwords().path}`);
      return;
    }
    await report(plan);
  } finally {
    questions?.close();
  }
}

async function report(plan) {
  const added = [];
  const kept = [];
  let differs = '';
  const packageDocument = await setUpBusiness(plan, (what, text) => {
    if (what === 'differs') differs = text;
    else (what === 'added' ? added : kept).push(text);
    if (what === 'added') console.log(`  added  ${text}`);
  });
  if (kept.length > 0) console.log(`  kept   ${kept.length} things that were there already`);
  console.log(added.length === 0 ? '\nNothing was changed.' : `\nReady. ${added.length} things were added.`);
  if (differs) console.log(`\nLOOK AT THIS: ${differs}`);
  if (existsSync(plan.passwords().path) && plan.staff) console.log(`\nThe staff passwords are in ${plan.passwords().path}\nHand each one out, then move that file to a safe place.`);
  console.log('\nThe tax settings are not confirmed. Have your accountant check them in Setup, Tax and discounts, and enter their name there.');
  console.log('\nThe server needs these settings, or nobody can void or close what they wrote themselves.\ndeploy/compose.yml sets them. On any other server, set them and start it again:\n');
  console.log(lifecycleSettings(packageDocument).join('\n'));
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((error) => {
    console.error(error instanceof SetupError || error instanceof UpgradeStopped || error?.name === 'StoreError' ? `\nStopped: ${error.message}` : error);
    process.exitCode = 1;
  });
}
