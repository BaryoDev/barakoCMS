// A name typed, and Enter pressed, before the list of clients or guests is read finds the person and does not offer to add them again.
// Run: node tests/browser/construction-early.spec.mjs
import assert from 'node:assert/strict';
import { check } from './construction-browser.mjs';

/** The list of people answers late, as on a slow line. */
const slowPeople = (page) => page.evaluate(async () => {
  const { LocalStore } = await import('./engine/local-store.mjs');
  const { list } = LocalStore.prototype;
  LocalStore.prototype.list = async function slow(type, ...rest) {
    if (type === 'customer') await new Promise((done) => { setTimeout(done, 2500); });
    return list.call(this, type, ...rest);
  };
});

const steps = ({ open, label, known, fresh }) => async (at) => {
  const { page, box, keep } = at;
  await slowPeople(page);
  await open(at);
  const typed = async (name) => { await box(label).fill(name); await page.keyboard.press('Enter'); };
  await typed(known.typed);
  await page.getByText('Looking...').or(box(fresh.label)).first().waitFor();
  assert.equal(await box(fresh.label).count(), 0, 'Somebody who is in the list is not added again.');
  await keep('early');
  await page.waitForFunction(([field, name]) => [...document.querySelectorAll('input[role=combobox]')].some((input) => input.value === name && input.labels[0]?.innerText.startsWith(field)), [label, known.name]);
  await box(label).fill('');
  await box(label).fill('Zenaida Nobody');
  await page.getByRole('option', { name: /^Add new.*Zenaida Nobody/ }).waitFor();
  await page.getByText('Looking...').waitFor({ state: 'detached' });
  await page.keyboard.press('Enter');
  await box(fresh.label).waitFor();
  assert.equal(await box(fresh.label).inputValue(), fresh.value);
};

await check('early-client', 'Enter pressed before the clients are read finds the client', steps({
  open: ({ button }) => button('New project').click(), label: 'Client', known: { typed: 'Salvaleon', name: 'Marivic Salvaleon' }, fresh: { label: 'New client', value: 'Zenaida Nobody' },
}));
await check('early-guest', 'Enter pressed before the guests are read finds the guest', steps({
  open: async ({ go, sees }) => { await go('#hotel-new'); await sees('3. Guest'); }, label: 'Guest', known: { typed: 'Hinay', name: 'Ramil Hinay' }, fresh: { label: 'Last name', value: 'Nobody' },
}), { business: 'hotel', role: 'Front desk', start: 'hotel-desk' });
