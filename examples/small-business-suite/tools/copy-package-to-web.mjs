// The browser needs the package and has no way to reach package/dist, so a copy sits in web/package as a module.
//   node tools/copy-package-to-web.mjs           writes web/package/suite.mjs
//   node tools/copy-package-to-web.mjs --check   writes nothing, fails when the copy is out of date
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const file = (path) => fileURLToPath(new URL(`../${path}`, import.meta.url));
const TARGET = file('web/package/suite.mjs');

export function webCopy() {
  const read = (name) => JSON.stringify(JSON.parse(readFileSync(file(`package/dist/${name}`), 'utf8')));
  return `// Written by tools/copy-package-to-web.mjs from package/dist. Do not edit.\nexport const packageDocument = ${read('full.json')};\nexport const selfTransitions = ${read('self-transitions.json')};\n`;
}
export const copyIsCurrent = () => existsSync(TARGET) && readFileSync(TARGET, 'utf8') === webCopy();

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  if (process.argv.includes('--check')) {
    if (!copyIsCurrent()) { console.error('web/package/suite.mjs is out of date. Run node tools/copy-package-to-web.mjs.'); process.exit(1); }
  } else {
    mkdirSync(dirname(TARGET), { recursive: true });
    writeFileSync(TARGET, webCopy());
  }
}
