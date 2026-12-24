import test from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync } from 'node:fs';

const web = new URL('../web/', import.meta.url);
// These two start as soon as they are loaded and need a browser.
const NEEDS_BROWSER = ['app.mjs', 'sw.js'];

test('Every screen and command file loads, so no import names something that is gone', async () => {
  const files = readdirSync(web, { recursive: true }).map((f) => f.replaceAll('\\', '/')).filter((f) => f.endsWith('.mjs') && !NEEDS_BROWSER.includes(f));
  assert.ok(files.filter((f) => f.includes('/screens/')).length > 50, 'the screens were found');
  const broken = [];
  for (const file of files) await import(new URL(file, web)).catch((e) => broken.push(`${file}: ${e.message}`));
  assert.deepEqual(broken, []);
});
