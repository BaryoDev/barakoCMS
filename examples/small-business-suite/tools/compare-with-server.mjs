#!/usr/bin/env node
// Replays one sequence of batches against the browser's LocalStore and a real server that runs the same package, and
// compares every status code, every message and every stored field.
//
//   SUITE_ADMIN_PASSWORD=... node tools/compare-with-server.mjs --url http://127.0.0.1:5111 [--random 200] [--seed 7] [--verbose]
//   ... --probes [--one-in 20]        asks how rules are read instead, by every template and one comparison in so many
//   ... --probes --record FILE        also writes the server's answers, for tests/rules.test.mjs
//
// The server must hold no entries yet and must allow the transitions in tests/fixtures/mini-self-transitions.json.

import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { ApiStore } from '../web/engine/api-store.mjs';
import { LocalStore, StoreError } from '../web/engine/local-store.mjs';
import { deepEqual } from '../web/engine/validate.mjs';
import { probePackage, probeSequence } from '../tests/fixtures/rule-probes.mjs';
import { randomSequence, sequence } from '../tests/fixtures/mini-sequence.mjs';

const fixture = (name) => JSON.parse(readFileSync(new URL(`../tests/fixtures/${name}.json`, import.meta.url), 'utf8'));
const PASSWORD = 'Made-Up-Pass-2026!';

/** Signs in an administrator, installs the package and gives one signed-in ApiStore for each role. */
export async function prepareServer({ baseUrl, packageDocument, roles, username = 'admin', password }) {
  const call = client(baseUrl);
  const admin = await call('POST', '/api/auth/login', { username, password });
  const signedIn = client(baseUrl, admin.token);
  const plan = await signedIn('POST', '/api/config/packages/plan', { document: packageDocument });
  await signedIn('POST', '/api/config/packages/install', { document: packageDocument, expectHash: plan.package.hash });
  const known = await signedIn('GET', '/api/roles?pageSize=100');
  const stores = {};
  for (const role of roles) {
    const name = `${role.toLowerCase().replaceAll(' ', '-')}-${Date.now()}`;
    await call('POST', '/api/auth/register', { username: name, password: PASSWORD, email: `${name}@example.com` });
    const store = new ApiStore({ baseUrl, packageDocument });
    await store.login(name, PASSWORD);
    await signedIn('POST', '/api/tenants/members', { email: `${name}@example.com`, roleIds: [ (known.items ?? known).find((candidate) => candidate.name === role).id] });
    await store.login(name, PASSWORD);
    stores[role] = store;
  }
  return stores;
}

function client(baseUrl, token) {
  return async (method, path, body) => {
    const response = await fetch(baseUrl + path, { method, body: body && JSON.stringify(body), headers: { 'content-type': 'application/json', ...(token && { authorization: `Bearer ${token}` }) } });
    const text = await response.text();
    if (!response.ok) throw new Error(`${method} ${path} answered ${response.status}: ${text}`);
    return text ? JSON.parse(text) : null;
  };
}

const outcome = async (action) => {
  try {
    const answer = await action();
    return { status: 200, answer };
  } catch (error) {
    if (!(error instanceof StoreError)) throw error;
    return { status: error.status, step: error.step, message: error.message };
  }
};

const perform = (store, { steps, key, update }) => outcome(() => (update ? store.update(update.id, update.data).then(() => null) : store.batch(steps, { key })));

/**
 * Runs the sequence on both sides. differences is empty when they agree; statuses counts what was seen.
 * items is a list, or a generator that is told after each item whether the server took it.
 */
export async function compare({ packageDocument, selfTransitions, remotes, items, onItem = null }) {
  const local = new LocalStore(packageDocument, { selfTransitions, user: Object.values(remotes)[0].user });
  const types = Object.keys(packageDocument.contentTypes);
  const reader = remotes.Owner;
  for (const type of types) if ((await reader.list(type)).length > 0) throw new Error(`The server already holds a '${type}'. Use an empty one.`);

  const differences = [];
  const statuses = {};
  const sequence = items[Symbol.iterator]();
  let batches = 0;
  for (let turn = sequence.next(); !turn.done;) {
    const item = turn.value;
    const remote = remotes[item.by ?? 'Owner'];
    local.user = remote.user;
    const [here, there] = [await perform(local, item), await perform(remote, item)];
    if (onItem) onItem(item, there);
    statuses[there.status] = (statuses[there.status] ?? 0) + 1;
    if (!sameOutcome(here, there)) differences.push({ name: item.name, batch: batches, item, here, there });
    batches++;
    turn = sequence.next(there.status === 200);
  }

  local.user = reader.user;
  let entries = 0;
  let fields = 0;
  for (const type of types) {
    const [here, there] = [await local.list(type), await reader.list(type)];
    const byId = new Map(there.map((entry) => [entry.id, entry]));
    if (here.length !== there.length) differences.push({ name: `count of ${type}`, here: here.length, there: there.length });
    for (const entry of here) {
      const other = byId.get(entry.id);
      entries++;
      for (const name of new Set([...Object.keys(entry.data), ...Object.keys(other?.data ?? {})])) {
        fields++;
        if (!deepEqual(entry.data[name] ?? null, other?.data[name] ?? null)) differences.push({ name: `${type}.${name} of ${entry.id}`, here: entry.data[name], there: other?.data[name] });
      }
      if (entry.state !== other?.state) differences.push({ name: `state of ${type} ${entry.id}`, here: entry.state, there: other?.state });
      if (other?.createdBy && other.createdBy !== entry.createdBy) differences.push({ name: `creator of ${type} ${entry.id}`, here: entry.createdBy, there: other.createdBy });
    }
  }
  return { differences, statuses, batches, entries, fields };
}

const spoken = (message) => message?.toLowerCase();
const sameOutcome = (here, there) => here.status === there.status && here.step === there.step && spoken(here.message) === spoken(there.message)
  && deepEqual(here.answer ?? null, there.answer ?? null);

export async function compareMini({ baseUrl, password, random = 0, seed = 1, onItem }) {
  const packageDocument = fixture('mini-package');
  const remotes = await prepareServer({ baseUrl, packageDocument, password, roles: ['Owner', 'Clerk'] });
  const items = (function* everything() {
    yield* sequence();
    yield* randomSequence(seed, random);
  })();
  return compare({ packageDocument, selfTransitions: fixture('mini-self-transitions'), remotes, items, onItem });
}

/** Asks both sides what they make of each template and comparison in tests/fixtures/rule-probes.mjs. */
export async function compareProbes({ baseUrl, password, oneIn = 1, onItem }) {
  const packageDocument = probePackage();
  const remotes = await prepareServer({ baseUrl, packageDocument, password, roles: ['Owner'] });
  return compare({ packageDocument, selfTransitions: {}, remotes, items: probeSequence(oneIn), onItem });
}

/** What the server said to each template, and the comparisons it let through. */
function recorder(file) {
  const answers = { templates: {}, passed: [], refused: 0 };
  const take = (item, there) => {
    const [{ contentType, data }] = item.steps;
    if (contentType.startsWith('say')) answers.templates[item.name] = { at: new Date().toISOString(), message: there.message ?? null };
    else if (there.status === 200) answers.passed.push([contentType.slice(2), data.Left, data.Right]);
    else answers.refused++;
  };
  return { take, save: () => writeFileSync(file, `{"templates":${JSON.stringify(answers.templates, null, 1)},\n"refused":${answers.refused},\n"passed":[\n${answers.passed.map((row) => JSON.stringify(row)).join(',\n')}\n]}\n`) };
}

async function main(args) {
  const option = (name, otherwise) => (args.includes(name) ? args[args.indexOf(name) + 1] : otherwise);
  const baseUrl = option('--url');
  const password = process.env.SUITE_ADMIN_PASSWORD;
  if (!baseUrl || !password) throw new Error('Give --url and set SUITE_ADMIN_PASSWORD.');
  const run = args.includes('--probes') ? compareProbes : compareMini;
  const record = args.includes('--record') ? recorder(option('--record')) : null;
  const print = (item, there) => console.log(`${there.status} ${item.name}: ${there.message ?? 'stored'}`);
  const result = await run({ baseUrl, password, random: Number(option('--random', 200)), seed: Number(option('--seed', 1)), oneIn: Number(option('--one-in', 1)),
    onItem: record?.take ?? (args.includes('--verbose') ? print : null),
  });
  record?.save();
  for (const difference of result.differences) console.log(JSON.stringify(difference));
  console.log(`${result.batches} batches (${Object.entries(result.statuses).map(([status, count]) => `${status}: ${count}`).join(', ')}), ${result.entries} entries and ${result.fields} fields compared, ${result.differences.length} differences.`);
  process.exitCode = result.differences.length === 0 ? 0 : 1;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).catch((error) => {
    console.error(error.message);
    process.exitCode = 1;
  });
}
