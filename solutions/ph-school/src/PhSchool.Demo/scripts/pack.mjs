// Turns a publish folder into the static site: drops what a browser never asks for, writes status.js
// from status.json, and writes the runtime again as base64 in plain scripts (see wwwroot/runtime.js).
import { cpSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [publish, statusFile, out] = process.argv.slice(2);
const CHUNK = 450_000;
const runtime = join(out, '_framework');

rmSync(out, { recursive: true, force: true });
mkdirSync(join(out, 'pack'), { recursive: true });
cpSync(join(publish, 'wwwroot'), out, { recursive: true, filter: f => !/\.(br|gz|map|pdb|symbols)$/.test(f) });

const status = JSON.parse(readFileSync(statusFile, 'utf8'));
writeFileSync(join(out, 'status.js'), `window.STATUS = ${JSON.stringify(status, null, 2)};\n`);

const names = readdirSync(runtime).sort();
const pack = [];
names.forEach((name, n) => {
  const bytes = readFileSync(join(runtime, name));
  for (let i = 0, part = 0; i < bytes.length; i += CHUNK, part++) {
    const text = `PACK(${JSON.stringify(name)}, ${part}, "${bytes.subarray(i, i + CHUNK).toString('base64')}");\n`;
    const src = `pack/${String(n + 1).padStart(2, '0')}-${part}.js`;
    writeFileSync(join(out, src), text);
    pack.push({ src, bytes: text.length });
  }
});

const size = name => statSync(join(runtime, name)).size;
const files = {
  directBytes: names.filter(n => !n.endsWith('.js')).reduce((sum, n) => sum + size(n), 0),
  packBytes: pack.reduce((sum, p) => sum + p.bytes, 0),
  pack,
};
writeFileSync(join(out, 'runtime-files.js'), `window.RUNTIME_FILES = ${JSON.stringify(files, null, 2)};\n`);
