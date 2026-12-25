import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';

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

test('The product has no sample page of the kit, not on a menu and not in its files', async () => {
  const { registry } = await import('../web/shell/registry.mjs');
  await import('../web/shell/setup-part.mjs');
  const screens = registry.parts().find((part) => part.id === 'setup').screens.map((screen) => screen.route);
  assert.ok(screens.includes('setup-device'), 'the shell put its own screens there');
  assert.ok(!screens.includes('setup-gallery'));
  assert.deepEqual(readdirSync(web, { recursive: true }).filter((file) => /gallery/i.test(file)), []);
});

test('Whoever may hold a drawer is led to a shift screen that is open to their role, in every kind of business', async () => {
  for (const part of ['hotel', 'pos', 'inventory', 'construction', 'books']) await import(`../web/parts/${part}/index.mjs`);
  const [{ shiftScreen }, { findScreen, mayOpen, visibleParts }, { businesses }] = await Promise.all([import('../web/parts/books/screens/drawer.mjs'), import('../web/shell/registry.mjs'), import('../web/demo/index.mjs')]);
  const kinds = [['hotel', 'pos', 'inventory', 'books'], ['hotel'], undefined, ...businesses.map((business) => business.parts)];
  assert.equal(kinds.length, 6);
  for (const parts of kinds) for (const role of ['Owner', 'Supervisor', 'Front desk', 'Cashier']) {
    const route = shiftScreen({ user: { role }, tenant: { parts } });
    assert.ok(mayOpen(findScreen(route), role), `${role} in ${parts}: ${route}`);
  }
  const onMenu = (role, parts) => visibleParts(role, parts).flatMap((part) => part.screens).map((screen) => screen.route);
  assert.equal(shiftScreen({ user: { role: 'Cashier' }, tenant: { parts: kinds[0] } }), 'pos-shift');
  assert.equal(shiftScreen({ user: { role: 'Front desk' }, tenant: { parts: kinds[0] } }), 'hotel-shift');
  assert.ok(onMenu('Cashier', businesses[0].parts).includes('pos-shift'), 'the cashier of the practice hotel finds the shift again');
});

test('A hotel with a till names its two shift screens apart and lists the shifts once, and nobody loses one by it', async () => {
  for (const part of ['hotel', 'pos', 'inventory', 'construction', 'books']) await import(`../web/parts/${part}/index.mjs`);
  const [{ findScreen, visibleParts }, { packageDocument }] = await Promise.all([import('../web/shell/registry.mjs'), import('../web/package/suite.mjs')]);
  const roles = Object.keys(packageDocument.roles);
  assert.ok(roles.length >= 6, `Only these roles: ${roles}`);
  const menu = (role, parts) => visibleParts(role, parts).flatMap((part) => part.screens);
  const shifts = (role, parts) => menu(role, parts).filter((s) => /shift/i.test(s.title)).map((s) => s.title);
  assert.deepEqual(shifts('Owner', ['hotel', 'pos', 'books']), ['Desk shift', 'Till shift', 'Shifts']);
  assert.deepEqual(shifts('Owner'), ['Desk shift', 'Till shift', 'Shifts']);
  assert.deepEqual(shifts('Cashier', ['hotel', 'pos', 'books']), ['Till shift']);
  for (const part of ['hotel', 'pos']) assert.deepEqual(shifts('Owner', [part, 'books']), ['Shift', 'Shifts'], part);
  for (const role of roles) {
    const both = menu(role, ['hotel', 'pos']).map((s) => s.route);
    assert.equal(both.includes('reports-shifts'), menu(role, ['pos']).some((s) => s.route === 'reports-till-shifts'), `${role} reads the shifts of the till in the one list`);
    if (both.includes('reports-shifts')) assert.ok(both.includes('hotel-shift'), `${role} can open a shift of the list`);
  }
  assert.ok(findScreen('reports-till-shifts'), 'an old address still opens');
});

test('A screen that is on no menu is opened from another screen', async () => {
  const { registry } = await import('../web/shell/registry.mjs');
  const hidden = registry.parts().flatMap((part) => part.screens).filter((screen) => screen.hidden).map((screen) => screen.route);
  assert.ok(hidden.length >= 15, `${hidden.length} are hidden`);
  const code = readdirSync(web, { recursive: true }).filter((file) => /^parts\/.*\/screens\/.*\.mjs$/.test(file)).map((file) => readFileSync(new URL(file, web), 'utf8')).join('\n');
  assert.deepEqual(hidden.filter((route) => !code.includes(`navigate('${route}'`) && !code.includes(`'${route}', {`)), []);
});
