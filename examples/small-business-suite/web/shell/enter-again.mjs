// Money that was taken or paid without internet, and refused because another device wrote on the same account first. Each entry of an account has
// its place in it, so the refused one can never be saved as it is. Here the same facts go once more through the command they came from, against the
// account as it is now. Nothing is sent before somebody has seen what changed and presses for it.
import { CommandError } from '../engine/errors.mjs';
import { dec } from '../engine/decimal.mjs';
import { isTyped } from './entry-words.mjs';
import { isPlaceTaken } from './errors.mjs';

const hotel = () => import('../parts/hotel/commands.mjs');
const till = () => import('../parts/pos/commands.mjs');
const project = () => import('../parts/construction/commands.mjs');
const purchases = () => import('../parts/inventory/commands.mjs');

const given = (d) => ({ method: d.Method, amount: d.Amount, tendered: d.Tendered, reference: d.Reference, bank: d.Bank, chequeNumber: d.ChequeNumber, note: d.Note });
const OWED = ['Owed before this', 'Owed after it'];
const HELD = ['Deposit held before this', 'Deposit held after it'];

/**
 * What can be entered again, and how its command is told the same facts. account: the field that names the account it has a place in. after(result): what
 * is then left; an entry takes its amount off that, or adds it where `adds` is set. Everything else a command works out from more than its own
 * facts (a progress billing, a sale on account), so it could come out as another entry than the one that was made.
 */
const WAYS = [
  { type: 'projectEntry', kind: 'Collection', account: 'Project', part: project, command: 'collect', says: OWED, after: (result) => result.left, input: (d) => ({ project: d.Project, amount: d.Collected, withheld: d.Withheld, method: d.Method ?? d.MethodKind, reference: d.Reference, date: d.BusinessDate, description: d.Description }) },
  { type: 'supplierPayment', account: 'Supplier', part: purchases, command: 'paySupplier', says: OWED, after: (result) => result.balance, input: (d) => ({ supplier: d.Supplier, receipt: d.Receipt, cost: d.Cost, fromDrawer: Boolean(d.Shift), ...given(d) }) },
  { type: 'payment', kind: 'Payment', account: 'Booking', part: hotel, command: 'takePayment', says: OWED, after: (result) => result.balance, input: (d) => ({ booking: d.Booking, ...given(d) }) },
  { type: 'payment', kind: 'Deposit', account: 'Booking', part: hotel, command: 'takeDeposit', says: HELD, adds: true, after: (result) => result.depositHeld, input: (d) => ({ booking: d.Booking, ...given(d) }) },
  { type: 'payment', kind: 'DepositUse', account: 'Booking', part: hotel, command: 'useDeposit', says: OWED, after: (result) => result.balance, input: (d) => ({ booking: d.Booking, amount: d.Amount, note: d.Note }) },
  { type: 'payment', kind: 'OnAccount', account: 'Booking', part: hotel, command: 'collectAccount', says: OWED, after: (result) => result.left, input: (d) => ({ customer: d.Customer, booking: d.Booking, ...given(d) }) },
  { type: 'payment', kind: 'Payment', account: 'Sale', part: till, command: 'collect', says: OWED, after: (result) => result.left, input: (d) => ({ sale: d.Sale, ...given(d) }) },
  { type: 'payment', kind: 'Deposit', account: 'Sale', part: till, command: 'addLayawayDeposit', says: OWED, after: (result) => result.left, input: (d) => ({ sale: d.Sale, ...given(d) }) },
];

/** The entry itself, when the batch holds nothing else but the turns that saves take on each other. */
function onlyEntry(steps) {
  const turns = new Set(steps.filter((step) => step.contentType === 'turn').map((step) => step.id));
  const own = steps.filter((step) => !turns.has(step.id));
  return own.length === 1 && own[0].op === 'create' ? own[0] : null;
}

function wayOf(steps) {
  const entry = onlyEntry(steps);
  // An approval was given for the account as it was then.
  if (!entry || entry.data.Approval) return null;
  const way = WAYS.find(({ type, kind, account }) => type === entry.contentType && (!kind || kind === entry.data.Kind) && entry.data[account]);
  return way ? { ...way, entry } : null;
}

/** Whether the server refused it for its place alone, and it is one that can be made again. A lost answer is no refusal: that one may be saved. */
export const canEnterAgain = ({ status, message, steps }, definitionOf) => status === 'conflict' && isPlaceTaken(message, definitionOf) && wayOf(steps) !== null;

const ANEW = 'It is still here and nothing was sent. If it is still right, take it out and enter it on its own screen.';
const moneyIn = (data) => dec(data.Amount ?? data.Collected ?? 0).add(data.Withheld ?? 0);
// How and when it was paid count too, though a person does not type the second of them.
const IS_FACT = ['MethodKind', 'PaidAt'];

/** What a person typed has to come out the same. Only the billing it pays is worked out again. */
function mustBeTheSame(type, before, after) {
  const text = (value) => (value === undefined || value === null ? '' : typeof value === 'number' ? dec(value).toString() : JSON.stringify(value));
  const isFact = (field) => (isTyped(type.name, field) || IS_FACT.includes(field.name)) && field.name !== 'Pays';
  const other = type.fields.filter((field) => isFact(field) && text(before[field.name]) !== text(after[field.name]));
  if (other.length > 0) throw new CommandError(`It cannot be made the same as it was: ${other.map((field) => field.displayName.toLowerCase()).join(', ')} would differ. ${ANEW}`);
}

/** What others wrote on the account since, from the place the refused entry was made for. */
async function writtenSince(store, { type, account, entry: { id, data } }) {
  const others = await store.list(type, { where: { [account]: data[account] } });
  return others.filter((one) => one.id !== id && Number(one.data.Seq) >= Number(data.Seq)).sort((a, b) => a.data.Seq - b.data.Seq).map((one) => {
    const gone = one.state === 'Voided';
    return { type, id: one.id, data: one.data, gone, sameMoney: !gone && moneyIn(one.data).eq(moneyIn(data)) };
  });
}

async function makeAgain(store, way, madeAt, ctx) {
  const { type, entry: { id, data } } = way;
  const shift = data.Shift && await store.get(data.Shift);
  if (shift && shift.state !== 'Open') throw new CommandError('The shift it was made in is closed. Press "Send again" once. Then it can be entered in an open shift, and after that here.');
  const then = { ...ctx, id: () => crypto.randomUUID(), now: new Date(data.PaidAt ?? madeAt), businessDate: data.BusinessDate, shift: data.Shift ?? null, again: undefined };
  const made = await (await way.part())[way.command](store, way.input(data), then);
  const entry = onlyEntry(made.steps);
  if (!entry) throw new CommandError(`It now needs more than it did, such as an approval. ${ANEW}`);
  mustBeTheSame({ name: type, ...store.definition(type) }, data, entry.data);
  // It keeps its id. What was made on this device for it still finds it, and a second one with the same id is refused.
  return { entry: entry.data, steps: made.steps.map((step) => (step.id === entry.id ? { ...step, id } : step)), after: dec(way.after(made.result)) };
}

/**
 * Makes a refused entry again for the account as it is on the server now, and sends nothing. Answers { key, steps, amounts, says, pays, meanwhile }:
 * amounts are the figures before and after it, which says names, pays the billing then and now, and meanwhile what others wrote on the account since.
 * When it no longer fits, the error says why in the words of its command, and has meanwhile too.
 */
export async function workOutAgain(store, key, ctx) {
  await store.sync();
  const item = store.queue().find((one) => one.key === key);
  if (!item || !canEnterAgain(item, (type) => store.definition(type))) throw new CommandError('This entry changed meanwhile. Close this and look at the list again.');
  const way = wayOf(item.steps);
  const meanwhile = await writtenSince(store, way);
  const mustBeOnline = () => { if (!store.status.online) throw new CommandError('This needs the internet, to see what others wrote on the same account. Nothing was sent, and the entry is still here.'); };
  mustBeOnline();
  const { entry, steps, after } = await makeAgain(store, way, item.at, ctx).catch((error) => { throw Object.assign(error, { meanwhile }); });
  const before = way.adds ? after.sub(moneyIn(entry)) : after.add(moneyIn(entry));
  const pays = await Promise.all([way.entry.data.Pays, entry.Pays].map(async (bill) => (bill ? (await store.get(bill))?.data.Number ?? null : null)));
  mustBeOnline();
  return { key, steps, says: way.says, amounts: [before.toNumber(), after.toNumber()], pays, meanwhile };
}

/**
 * Sends what workOutAgain showed, in the place of the refused one. The store lets only an entry go that the server has answered with a refusal, so there
 * is never a second one. Answers 'saved', 'waits' when the internet went away, or 'refused' when somebody was first again.
 */
export async function sendAgainAs(store, { key, steps }) {
  const { id } = onlyEntry(steps);
  await store.revise(key, () => steps);
  const left = store.queue().find((item) => item.steps.some((step) => step.op === 'create' && step.id === id));
  return !left ? 'saved' : left.status === 'conflict' ? 'refused' : 'waits';
}
