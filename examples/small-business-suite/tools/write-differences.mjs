// Writes docs/differences.md for the owner and the accountant: every single reason the comparison can give, with the earlier way and an example.
//   node tools/write-differences.mjs           writes docs/differences.md
//   node tools/write-differences.mjs --check   writes nothing, fails when the page is out of date
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { HOTEL_REASONS } from '../web/compare/explain/hotel-reasons.mjs';
import { REFUSED_REASONS } from '../web/compare/explain/refused.mjs';
import { REASON_TEXTS } from '../web/compare/explain/shop-reasons.mjs';
import { FACTS_NO_FIGURE } from './differences/facts.mjs';
import { HOTEL_GROUPS, HOTEL_NO_FIGURE } from './differences/hotel.mjs';
import { SHOP_GROUPS, SHOP_NO_FIGURE } from './differences/shop.mjs';

const TARGET = fileURLToPath(new URL('../docs/differences.md', import.meta.url));
const FOR_THE_OWNER = new Set(['amountPerCharge', 'perBill', 'marginOnSales']);
const RIGHT = { suite: 'The suite.', earlier: 'The earlier way.' };

const single = (reasons) => Object.fromEntries(Object.entries(reasons).filter(([id]) => !id.includes('+')));
export const PARTS = [
  { name: 'Hotel', groups: HOTEL_GROUPS, noFigure: HOTEL_NO_FIGURE, reasons: single(HOTEL_REASONS) },
  { name: 'Shop', groups: SHOP_GROUPS, noFigure: SHOP_NO_FIGURE, reasons: single(REASON_TEXTS) },
];
/** The same in the hotel and in the shop. */
export const REFUSED = { name: 'Facts', groups: [], noFigure: FACTS_NO_FIGURE, reasons: REFUSED_REASONS };

/** Every entry once, and an error when a reason has no entry or an entry has no reason. */
export function entriesOf({ name, groups, noFigure, reasons }) {
  const entries = [...groups.flatMap(([, list]) => list), ...noFigure].map(([id, title, earlier, why, example]) => ({ id, title, earlier, why, example, ...reasons[id] }));
  const told = entries.map((entry) => entry.id);
  const wrong = [...Object.keys(reasons).filter((id) => !told.includes(id)), ...told.filter((id, i) => !reasons[id] || told.indexOf(id) !== i)];
  if (wrong.length > 0) throw new Error(`${name}: these need exactly one entry in tools/differences: ${wrong.join(', ')}.`);
  return entries;
}

const whoSays = ({ id, right }) => RIGHT[right] ?? (FOR_THE_OWNER.has(id) ? 'The owner decides.' : 'Ask the accountant.');

const told = (entry, right = whoSays(entry)) => `#### ${entry.title}

- **Earlier way:** ${entry.earlier}
- **Suite:** ${entry.text}
- **Which is right:** ${right} ${entry.why}
- **Example:** ${entry.example}
`;

const INTRO = `# Differences

For the owner of the hotel or the shop, and for the accountant. This page lists every reason we found why the suite gives another amount than
the way the business worked before. We call that the "earlier way".

How to read it:

- Each entry says what the earlier way did, what the suite does, which of the two we think is right and why, and gives one small example.
- All examples are made up. Amounts are in pesos. Unless an example says otherwise, the business is registered for VAT and prices include 12 percent VAT.
- "By law" means that we read the law. "Arithmetic", "bookkeeping" and "common sense" say that it is not a question of law.
- One amount can differ for two or more reasons at once. Then look for each of them here.
- Most differences are a mistake in the earlier way. A few are a choice, and those come first.

Nothing on this page is settled until an accountant has confirmed it. This is not tax advice.
`;

const SHARED_ROOM = `#### One senior or PWD who shares a room

- **Earlier way:** The whole room got the discount, however many guests shared it.
- **Suite:** The price is divided by the number of guests, and only the share of the senior or PWD gets the discount. A setting can change this to the whole room.
- **Which is right:** Ask the accountant. The law does not say how to divide a room. See question 3 in the list for the accountant.
- **Example:** Two guests share a room of 1,120.00, and one of them is a senior. The earlier way charges 800.00. The suite charges 400.00 for the senior and 560.00 for the other guest, together 960.00.
`;

const ALSO_ASK = `The list for the accountant is in "accountant-questions.md". It has more questions that change amounts on this page: whether the business is
registered for VAT (1), promos for seniors and PWDs (8 and 9), the VAT on a deposit (6), rounding (12), and the 5 percent for groceries (16).
`;

function askFirst(parts) {
  const asked = (wanted) => parts.map(({ name, noFigure, entries }) => {
    const left = new Set(noFigure.map(([id]) => id));
    return [name, entries.filter((entry) => entry.right === 'ask' && !left.has(entry.id) && FOR_THE_OWNER.has(entry.id) === wanted)];
  }).filter(([, list]) => list.length > 0);
  const listed = (groups) => groups.map(([name, list]) => `### ${name}\n\n${name === 'Hotel' && !FOR_THE_OWNER.has(list[0].id) ? `${SHARED_ROOM}\n` : ''}${list.map((entry) => told(entry)).join('\n')}`).join('\n');
  return `## Ask the accountant first\n\n${ALSO_ASK}\n${listed(asked(false))}\n## The owner decides\n\nThese are choices of the business, not of law.\n\n${listed(asked(true))}`;
}

function partOf({ name, groups, entries }) {
  const byId = new Map(entries.map((entry) => [entry.id, entry]));
  const chapters = groups.map(([title, list]) => [title, list.map(([id]) => byId.get(id)).filter((entry) => entry.right !== 'ask')]).filter(([, list]) => list.length > 0);
  return `## ${name}\n\n${chapters.map(([title, list]) => `### ${name}: ${title.toLowerCase()}\n\n${list.map((entry) => told(entry)).join('\n')}`).join('\n')}`;
}

function withoutFigure(parts) {
  const list = parts.flatMap(({ noFigure, entries }) => noFigure.map(([id]) => entries.find((entry) => entry.id === id)));
  const right = (entry) => (entry.right === 'ask' ? 'Not known.' : whoSays(entry));
  return `## When there is no figure to compare\n\nHere the suite shows nothing, or the comparison cannot say more.\n\n${list.map((entry) => told(entry, right(entry))).join('\n')}`;
}

export function differencesPage() {
  const parts = PARTS.map((part) => ({ ...part, entries: entriesOf(part) }));
  return `${[INTRO, askFirst(parts), ...parts.map(partOf), withoutFigure([...parts, { ...REFUSED, entries: entriesOf(REFUSED) }])].join('\n').trimEnd()}\n`;
}

export const pageIsCurrent = () => readFileSync(TARGET, 'utf8') === differencesPage();

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  if (!process.argv.includes('--check')) writeFileSync(TARGET, differencesPage());
  else if (!pageIsCurrent()) {
    console.error('docs/differences.md is out of date. Run node tools/write-differences.mjs.');
    process.exit(1);
  }
}
