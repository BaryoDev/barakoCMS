#!/usr/bin/env node
// Saves everything the business entered as CSV files that any spreadsheet opens, one file for each kind of entry. It changes nothing.
//
//   node tools/save-copy.mjs ~/hotel-copy
//   node tools/save-copy.mjs ~/hotel-copy --server http://127.0.0.1:5005 --admin admin
//
// The password of the administrator is asked for, or read from SUITE_ADMIN_PASSWORD. The files hold guest details and ID numbers.
import { existsSync, mkdirSync, readFileSync, readdirSync, realpathSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { ApiStore } from '../web/engine/api-store.mjs';
import { toCsv } from '../web/shell/csv.mjs';
import { asker, KINDS, packageFor, SetupError } from './setup-business.mjs';

// How saves wait for each other says nothing to a reader.
const LEFT_OUT = new Set(['turn']);
const nameOf = (data) => data.GuestName ?? data.Number ?? data.Name ?? ([data.FirstName, data.LastName].filter(Boolean).join(' ') || (data.Code ?? data.Description));

/** { 'booking.csv': text }: a row for each entry, voided ones too, with the name beside each reference to another entry. */
export async function copyOf(store, packageDocument) {
  const read = {};
  for (const type of Object.keys(packageDocument.contentTypes).filter((name) => !LEFT_OUT.has(name))) {
    const entries = await store.list(type, { limit: Infinity });
    if (entries.capped) throw new SetupError(`Only ${entries.length} of ${entries.total} entries of ${type} could be read. Nothing was saved.`);
    read[type] = entries;
  }
  const names = new Map(Object.values(read).flat().map((entry) => [entry.id, nameOf(entry.data)]));
  return Object.fromEntries(Object.entries(read).filter(([, entries]) => entries.length > 0).map(([type, entries]) => {
    const { fields } = packageDocument.contentTypes[type];
    const columns = [{ title: 'Id', key: 'id' }, { title: 'State', key: 'state' }, ...fields.flatMap(({ name, displayName, type: kind }) => {
      const title = displayName ?? name;
      const column = { title, key: `data.${name}`, type: kind };
      return kind === 'reference' ? [{ title, value: (entry) => names.get(entry.data[name]) }, { ...column, title: `${title} (Id)` }] : [column];
    })];
    return [`${type}.csv`, toCsv(columns, entries)];
  }));
}

async function main() {
  const { values, positionals: [folder] } = parseArgs({ allowPositionals: true, options: { server: { type: 'string', default: 'http://127.0.0.1:5005' }, admin: { type: 'string', default: 'admin' }, help: { type: 'boolean', short: 'h' } } });
  if (values.help || !folder) {
    const lines = readFileSync(fileURLToPath(import.meta.url), 'utf8').split('\n').slice(1);
    console.log(lines.slice(0, lines.findIndex((line) => !line.startsWith('//'))).map((line) => line.slice(3)).join('\n'));
    return;
  }
  const target = resolve(folder);
  if (existsSync(target) && readdirSync(target).length > 0) throw new SetupError(`${target} is not empty. Name a new folder.`);
  const questions = process.stdin.isTTY ? asker() : null;
  try {
    const password = process.env.SUITE_ADMIN_PASSWORD ?? await questions?.hidden(`Password of ${values.admin}`);
    if (!password) throw new SetupError('The password of the administrator is missing. Put it in the variable SUITE_ADMIN_PASSWORD.');
    const open = async (kind) => {
      const packageDocument = packageFor(kind);
      const store = new ApiStore({ baseUrl: values.server, packageDocument });
      await store.login(values.admin, password);
      return { store, packageDocument };
    };
    // The server knows only the types of its own kind of business.
    const [business] = await (await open('full')).store.list('business');
    if (!business) throw new SetupError('This server has no business in it yet.');
    const { store, packageDocument } = await open(Object.keys(KINDS).find((kind) => KINDS[kind] === business.data.Kind) ?? 'full');
    const files = await copyOf(store, packageDocument);
    mkdirSync(target, { recursive: true, mode: 0o700 });
    for (const [name, text] of Object.entries(files)) writeFileSync(join(target, name), `\ufeff${text}`, { mode: 0o600 });
    console.log(`Saved ${Object.keys(files).length} files in ${target}\nThey hold guest details: keep them where only the owner can open them.`);
  } finally {
    questions?.close();
  }
}

if (process.argv[1] && realpathSync(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((error) => {
    console.error(error instanceof SetupError || error?.name === 'StoreError' ? `\nStopped: ${error.message}` : error);
    process.exitCode = 1;
  });
}
