// What passes between the contractor and the client. Every entry takes the next place in its project, so two people
// posting at once cannot both build on the same figures: the second is refused by the server and tries again.
import { contractItems, entriesOf, percentsOf, positionOf, standing } from '../position.mjs';
import {
  ZERO, amount, amountAboveZero, command, create, dated, dec, fail, find, findProject, moneyFrom, needText, numberFrom, openDate, stateText, textOf, vatOfContract,
} from './common.mjs';

const MEANS = ['Cash', 'Card', 'Cheque', 'EWallet', 'BankTransfer'];
const HUNDRED = dec(100);

async function open(store, input, ctx, states = ['Ongoing', 'Completed']) {
  const project = await findProject(store, input.project);
  if (!states.includes(project.state)) fail(`${stateText(project)}.`, 'project');
  const [date, entries] = await Promise.all([openDate(store, input, ctx), entriesOf(store, project.id)]);
  return { project, date, entries, position: positionOf(entries) };
}

function entryStep(ctx, { project, entries, date }, data) {
  return create('projectEntry', ctx.id(), { Project: project.id, Seq: entries.length + 1, ...dated(date), ...data });
}

/** { project, amount, date, description }: without an amount, the contract's advance rate times the contract. */
export async function billAdvance(store, input, ctx) {
  const at = await open(store, input, ctx, ['Ongoing']);
  const { contract, advance, advanceLeft, billed } = at.position;
  const agreed = contract.mul(amount(at.project.data.AdvanceRate)).round(2).sub(advance);
  const asked = input.amount === undefined ? agreed : amountAboveZero(input.amount);
  if (asked.cmp(ZERO) <= 0) fail('The contract has no advance payment left to bill.', 'amount');
  if (advance.add(asked).cmp(contract) > 0) fail(`The advance would be above the contract, ${contract.toFixed(2)}.`, 'amount');
  const room = contract.sub(billed).sub(advanceLeft);
  if (asked.cmp(room) > 0) fail(`Only ${room.max(ZERO).toFixed(2)} of the work is still to bill, and an advance is taken back from that.`, 'amount');
  const step = entryStep(ctx, at, { Kind: 'Advance', Description: textOf(input.description) || 'Advance payment', Advance: asked.toNumber() });
  return command(ctx, input, [step], { id: step.id, netBilled: asked.toNumber() });
}

/** What a progress billing would hold, for the screen and for the command: { lines, data, preview }. */
export async function draftProgress(store, input, { project, entries, position, date }) {
  const items = await contractItems(store, project.id);
  const before = percentsOf(entries);
  const typed = new Map((input.percents ?? []).map(({ item, percent }) => [item, numberFrom(percent, 'percents', 'The percent') ?? ZERO]));
  const stranger = [...typed.keys()].find((id) => !items.some((item) => item.id === id));
  if (stranger) fail('A work item on this billing is not in the contract.', 'percents');
  const lines = items.map(({ id, data }) => {
    const was = dec(before.get(id) ?? 0);
    const percent = typed.get(id) ?? was;
    if (percent.cmp(ZERO) < 0 || percent.cmp(HUNDRED) > 0) fail(`${data.Description}: the percent done must be from 0 to 100.`, 'percents');
    if (percent.cmp(was) < 0) fail(`${data.Description} was already billed at ${was} percent. Cancel that billing first.`, 'percents');
    return { Item: id, Estimate: data.Estimate, Percent: percent.toNumber(), Base: data.Amount, Amount: amount(data.Amount).mul(percent).div(HUNDRED).round(2).toNumber() };
  }).filter((line) => line.Percent > 0);
  const toDate = lines.reduce((sum, line) => sum.add(amount(line.Amount)), ZERO);
  const { RetentionRate } = project.data;
  const data = { Kind: 'Progress', Progress: lines, GrossToDate: toDate.toNumber(), PreviousGross: position.billed.toNumber(), RetentionRate, ...await vatOfContract(store, project, date) };
  const plain = store.preview('projectEntry', data);
  data.Recovery = recoveryOf(input, project, position, { gross: amount(plain.Gross), retention: amount(plain.Retention), isLast: toDate.eq(position.contract) }).toNumber();
  return { lines, data, preview: store.preview('projectEntry', data) };
}

/** The agreed share of this billing, never more than the advance left. The last billing takes all that is left. */
function recoveryOf(input, project, { advanceLeft }, { gross, retention, isLast }) {
  if (input.recovery !== undefined) {
    const asked = moneyFrom(input.recovery, 'recovery', 'The advance recovery');
    if (asked.cmp(advanceLeft) > 0) fail(`Only ${advanceLeft.toFixed(2)} of the advance is left to recover.`, 'recovery');
    return asked;
  }
  const share = isLast ? advanceLeft : gross.mul(amount(project.data.RecoveryRate)).round(2);
  return share.min(advanceLeft, gross.sub(retention).max(ZERO));
}

/** { project, percents: [{ item, percent }], date, recovery, description }: percents are of the whole item, to date. */
export async function billProgress(store, input, ctx) {
  const at = await open(store, input, ctx);
  if (!at.position.released.isZero()) fail('The retention was already released, so nothing more can be billed as progress.', 'project');
  const { data, preview } = await draftProgress(store, input, at);
  if (preview.Gross < 0) fail('The work done to date is below what was already billed. Cancel the last billing instead.', 'percents');
  if (preview.Gross === 0) fail('Nothing new was done since the last billing.', 'percents');
  const ordinal = standing(at.entries).filter((entry) => entry.data.Kind === 'Progress').length + 1;
  const step = entryStep(ctx, at, { ...data, Description: textOf(input.description) || `Progress billing ${ordinal}` });
  const { Gross, Vat, Retention, NetBilled } = preview;
  return command(ctx, input, [step], { id: step.id, gross: Gross, vat: Vat, retention: Retention, recovery: data.Recovery, netBilled: NetBilled });
}

/** { project, date }: bills the whole retention held, once, after the work is completed. */
export async function releaseRetention(store, input, ctx) {
  const at = await open(store, input, ctx);
  if (at.project.state !== 'Completed') fail('Mark the project completed before releasing the retention.', 'project');
  if (!at.position.released.isZero()) fail('The retention of this project was already released.', 'project');
  if (at.position.retentionHeld.isZero()) fail('No retention is held on this project.', 'project');
  const held = at.position.retentionHeld.toNumber();
  const step = entryStep(ctx, at, { Kind: 'Release', Description: textOf(input.description) || 'Release of retention', Release: held });
  return command(ctx, input, [step], { id: step.id, netBilled: held });
}

/** { project, amount, withheld, method, reference, date, description }: withheld is the tax the client kept for a certificate. */
export async function collect(store, input, ctx) {
  const at = await open(store, input, ctx);
  if (!MEANS.includes(input.method)) fail('Choose the way it was paid.', 'method');
  const [paid, withheld] = [moneyFrom(input.amount, 'amount'), moneyFrom(input.withheld, 'withheld', 'The tax withheld')];
  const whole = paid.add(withheld);
  if (whole.isZero()) fail('The amount must be above zero.', 'amount');
  if (whole.cmp(at.position.owed) > 0) fail(`Only ${at.position.owed.toFixed(2)} is owed on this project.`, 'amount');
  const step = entryStep(ctx, at, {
    Kind: 'Collection', Description: textOf(input.description) || 'Collection', Collected: paid.toNumber(), Withheld: withheld.isZero() ? undefined : withheld.toNumber(),
    MethodKind: input.method, Reference: input.reference,
  });
  return command(ctx, input, [step], { id: step.id, left: at.position.owed.sub(whole).toNumber() });
}

const OPPOSITE = ['Recovery', 'Advance', 'Release', 'Collected', 'Withheld'];

/** { entry, reason, date }: posts the exact opposite of a billing or a collection. Progress billings go last one first. */
export async function cancelEntry(store, input, ctx) {
  const { id, data } = await find(store, 'projectEntry', input.entry, 'Choose the entry to cancel.', 'entry');
  if (['Contract', 'Variation'].includes(data.Kind)) fail('A contract or a variation order is changed by another variation order.', 'entry');
  if (data.Kind === 'Cancel') fail('This entry is itself a cancellation.', 'entry');
  const reason = needText(input.reason, 'Write the reason.', 'reason');
  const at = await open(store, { ...input, project: data.Project }, ctx);
  if (at.entries.some((entry) => entry.data.Cancels === id)) fail('This entry was already cancelled.', 'entry');
  const last = standing(at.entries).filter((entry) => entry.data.Kind === 'Progress').at(-1);
  if (data.Kind === 'Progress' && last?.id !== id) fail('Cancel the later progress billings first.', 'entry');
  if (at.date < data.BusinessDate) fail('It cannot be cancelled on a date before it was posted.', 'date');
  const turned = Object.fromEntries(OPPOSITE.filter((field) => data[field]).map((field) => [field, amount(data[field]).neg().toNumber()]));
  const step = entryStep(ctx, at, {
    Kind: 'Cancel', Cancels: id, Description: `Cancels ${data.Number}: ${reason}`, GrossToDate: data.PreviousGross, PreviousGross: data.GrossToDate,
    RetentionRate: data.RetentionRate, VatRate: data.VatRate, MethodKind: data.MethodKind, ...turned,
  });
  return command(ctx, input, [step], { id: step.id });
}
