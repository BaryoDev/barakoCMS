import test from 'node:test';
import assert from 'node:assert/strict';
import { differencesPage, entriesOf, pageIsCurrent, PARTS, REFUSED } from '../tools/write-differences.mjs';

const page = differencesPage();

test('The page of differences tells every single reason of the hotel and the shop once, with the earlier way, the suite, who is right and an example', () => {
  assert.equal(PARTS.length, 2);
  for (const part of PARTS) {
    const entries = entriesOf(part);
    assert.ok(entries.length > 50, part.name);
    assert.equal(entries.length, Object.keys(part.reasons).length);
    for (const { id, title, earlier, text, why, example } of entries) {
      assert.equal(page.split(`#### ${title}\n\n- **Earlier way:** ${earlier}\n- **Suite:** ${text}\n- **Which is right:** `).length, 2, `${part.name} ${id}`);
      assert.ok(page.includes(` ${why}\n- **Example:** ${example}\n`), `${part.name} ${id}`);
      assert.match(example, /\d/, `${part.name} ${id} has no amount in its example`);
    }
  }
});

test('The page tells every reason for facts that are not taken, with an example', () => {
  const entries = entriesOf(REFUSED);
  assert.equal(entries.length, 9);
  for (const { id, title, earlier, text, why, example } of entries) {
    assert.equal(page.split(`#### ${title}\n\n- **Earlier way:** ${earlier}\n- **Suite:** ${text}\n- **Which is right:** The suite. ${why}\n- **Example:** ${example}\n`).length, 2, id);
    assert.match(example, /\d/, id);
  }
});

test('The page of differences in docs is the one the reasons give today', () => {
  assert.ok(pageIsCurrent(), 'Run node tools/write-differences.mjs.');
});

test('A reason without an entry stops the page, and so does an entry without a reason', () => {
  const [hotel] = PARTS;
  assert.throws(() => entriesOf({ ...hotel, reasons: { ...hotel.reasons, somethingNew: { text: 'New.', right: 'suite' } } }), /somethingNew/);
  const { better, ...others } = hotel.reasons;
  assert.ok(better);
  assert.throws(() => entriesOf({ ...hotel, reasons: others }), /better/);
});

test('What has to be asked stands before everything else', () => {
  const asked = PARTS.flatMap((part) => {
    const withoutFigure = part.noFigure.map(([id]) => id);
    return entriesOf(part).filter((entry) => entry.right === 'ask' && !withoutFigure.includes(entry.id));
  });
  assert.ok(asked.length > 5);
  for (const { title } of asked) assert.ok(page.indexOf(`#### ${title}\n`) < page.indexOf('\n## Hotel\n'), title);
});

test('The page of differences is plain text for an owner: no ids, no code and plain characters', () => {
  assert.doesNotMatch(page, /[^\x20-\x7e\n]/);
  assert.doesNotMatch(page, /\b[a-z]+[A-Z]\w*|[`_{}<>]|undefined|null/);
});
