// What passes between the contractor and the client. Every entry takes the next place in its project, so two people
// posting at once cannot both build on the same figures: the second is refused by the server and tries again.
import { showDate } from '../../../shell/dates.mjs';
import { askedOf, contractItems, entriesOf, namesOf, newestPaid, overpaidOf, paymentsOf, percentsOf, positionOf, standing } from '../position.mjs';
import {
  VAT_FIRST, ZERO, amount, amountAboveZero, command, create, dated, dec, drawerFor, fail, find, findProject, isBlank, moneyFrom, needText, numberFrom, pastDate, stateText, textOf, undoDate, vatOfContract,
} from './common.mjs';
import { paidBy, wayOf, waysToPay } from '../ways-to-pay.mjs';

const HUNDRED = dec(100);

async function open(store, input, ctx, { states = ['Ongoing', 'Completed'], of } = {}) {
  const project = await findProject(store, input.project);
  if (!states.includes(project.state)) fail(`${stateText(project)}.`, 'project');
  const [date, entries] = await Promise.all([of ? undoDate(store, ctx, of, input.date) : pastDate(store, input, ctx), entriesOf(store, project.id)]);
  return { project, date, entries, position: positionOf(entries) };
}

async function wayFrom(store, input, missing) {
  const way = wayOf(await waysToPay(store), input.method) ?? fail(missing, 'method');
  if (way.needsReference && isBlank(input.reference)) fail(`Write the reference number of the ${way.name} payment.`, 'reference');
  return way;
}

function entryStep(ctx, { project, entries, date }, data) {
  return create('projectEntry', ctx.id(), { Project: project.id, Seq: entries.length + 1, ...dated(date), ...data });
}

/** { project, amount, date, description }: without an amount, the contract's advance rate times the contract. */
export async function billAdvance(store, input, ctx) {
  const at = await open(store, input, ctx, { states: ['Ongoing'] });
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
  if (toDate.cmp(position.contract) > 0) {
    const takenOff = items.filter(({ id, data }) => data.Amount < 0 && !lines.some((line) => line.Item === id && line.Percent === 100)).map(({ data }) => data.Description);
    fail(`Together this is ${toDate.toFixed(2)}, above the contract of ${position.contract.toFixed(2)}. Mark the work that was taken off as done too, because it lowers the total: ${takenOff.join(', ')}.`, 'percents');
  }
  const { RetentionRate } = project.data;
  const data = { Kind: 'Progress', Progress: lines, GrossToDate: toDate.toNumber(), PreviousGross: position.billed.toNumber(), RetentionRate, ...VAT_FIRST, ...await vatOfContract(store, project, date) };
  const plain = store.preview('projectEntry', data);
  data.Recovery = recoveryOf(input, project, position, { gross: amount(plain.Gross), retention: amount(plain.Retention), isLast: toDate.eq(position.contract) }).toNumber();
  return { lines, data, preview: store.preview('projectEntry', data) };
}

/**
 * The agreed share of this billing, never more than the advance left, and never so little that the client is asked for more than the contract in all.
 * The last billing takes all that is left. What does not fit in it comes off the retention.
 */
function recoveryOf(input, project, position, { gross, retention, isLast }) {
  const { advanceLeft, contract } = position;
  const room = gross.sub(retention).max(ZERO);
  const least = askedOf(position).add(room).sub(contract).max(ZERO).min(advanceLeft, room);
  if (input.recovery !== undefined) {
    const asked = moneyFrom(input.recovery, 'recovery', 'The advance recovery');
    if (asked.cmp(advanceLeft) > 0) fail(`Only ${advanceLeft.toFixed(2)} of the advance is left to recover.`, 'recovery');
    if (asked.cmp(least) < 0) fail(`This billing takes back at least ${least.toFixed(2)} of the advance, or the client would pay more than the contract in all.`, 'recovery');
    return asked;
  }
  const share = isLast ? advanceLeft : gross.mul(amount(project.data.RecoveryRate)).round(2);
  return share.max(least).min(advanceLeft, room);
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

/** { project, date }: bills the whole retention held, once, after the work is completed. An advance still open comes off it. */
export async function releaseRetention(store, input, ctx) {
  const at = await open(store, input, ctx);
  if (at.project.state !== 'Completed') fail('Mark the project completed before releasing the retention.', 'project');
  if (!at.position.released.isZero()) fail('The retention of this project was already released.', 'project');
  if (at.position.retentionHeld.isZero()) fail('No retention is held on this project.', 'project');
  const { retentionHeld: held, advanceLeft } = at.position;
  const recovery = held.min(advanceLeft);
  const step = entryStep(ctx, at, {
    Kind: 'Release', Description: textOf(input.description) || 'Release of retention', Release: held.toNumber(), Recovery: recovery.isZero() ? undefined : recovery.toNumber(),
  });
  return command(ctx, input, [step], { id: step.id, recovery: recovery.toNumber(), netBilled: held.sub(recovery).toNumber() });
}

/** { project, amount, withheld, method, reference, date, description }: withheld is the tax the client kept for a certificate. */
export async function collect(store, input, ctx) {
  const at = await open(store, input, ctx);
  const way = await wayFrom(store, input, 'Choose the way it was paid.');
  const [paid, withheld] = [moneyFrom(input.amount, 'amount'), moneyFrom(input.withheld, 'withheld', 'The tax withheld')];
  const whole = paid.add(withheld);
  if (whole.isZero()) fail('The amount must be above zero.', 'amount');
  if (whole.cmp(at.position.owed) > 0) fail(`Only ${at.position.owed.toFixed(2)} is owed on this project.`, 'amount');
  const left = at.position.owed.sub(whole);
  const billing = newestPaid(at.entries, left);
  if (billing?.data.BusinessDate > at.date) fail(`This pays ${billing.data.Number} of ${showDate(billing.data.BusinessDate)}. A payment is not dated before its billing.`, 'date');
  const step = entryStep(ctx, at, {
    Kind: 'Collection', Pays: billing?.id, Shift: await drawerFor(store, ctx, { means: way.kind, date: at.date }),
    Description: textOf(input.description) || 'Collection', Collected: paid.toNumber(), Withheld: withheld.isZero() ? undefined : withheld.toNumber(),
    ...paidBy(way), Reference: input.reference,
  });
  return command(ctx, input, [step], { id: step.id, left: left.toNumber() });
}

/**
 * { project, amount, method, reference, date }: gives back what the client paid above the contract, all of it without an amount. What the client still
 * owes is taken off first, so only the rest is paid out.
 */
export async function giveBack(store, input, ctx) {
  const at = await open(store, input, ctx);
  const { owed, contract, billed } = at.position;
  const overpaid = overpaidOf(at.position, at.project.state);
  if (overpaid.isZero()) fail('The client did not pay more than the work and the retention come to.', 'project');
  const back = isBlank(input.amount) ? overpaid : amountAboveZero(input.amount);
  if (back.cmp(overpaid) > 0) fail(`Only ${overpaid.toFixed(2)} was paid too much.`, 'amount');
  const paid = back.sub(owed).max(ZERO);
  const way = paid.isZero() ? null : await wayFrom(store, input, 'Choose how it is given back.');
  const step = entryStep(ctx, at, {
    Kind: 'Return', Description: textOf(input.description) || 'Given back to the client', Advance: back.neg().toNumber(),
    ...(way && { Collected: paid.neg().toNumber(), ...paidBy(way), Reference: input.reference, Shift: await drawerFor(store, ctx, { means: way.kind, date: at.date }) }),
  });
  const warnings = at.project.state === 'Completed' && contract.cmp(billed) > 0 ? [`${contract.sub(billed).toFixed(2)} of approved work is not billed.`] : [];
  return command(ctx, input, [step], { id: step.id, paid: paid.toNumber(), warnings });
}

const OPPOSITE = ['Recovery', 'Advance', 'Release', 'Collected', 'Withheld'];

/** What was built on this billing is cancelled before it, and the message names it. */
function refuseStanding({ entries, position }, billing) {
  const { Kind, Seq, Advance } = billing.data;
  if (!['Advance', 'Progress', 'Release'].includes(Kind)) return;
  const kept = standing(entries);
  const later = kept.filter(({ data }) => data.Kind === 'Progress' && data.Seq > Seq);
  if (Kind === 'Progress' && later.length > 0) fail(`Cancel the later progress billings first: ${namesOf(later.reverse())}.`, 'entry');
  const release = kept.find(({ data }) => data.Kind === 'Release');
  if (Kind === 'Progress' && release) fail(`The retention was already released. Cancel ${namesOf([release])} first.`, 'entry');
  if (Kind === 'Advance' && position.advanceLeft.cmp(amount(Advance)) < 0) {
    const takers = kept.filter(({ data }) => amount(data.Recovery).cmp(ZERO) > 0 || data.Kind === 'Return');
    fail(`Part of this advance was already taken back. Cancel first what took it back: ${namesOf(takers.reverse())}.`, 'entry');
  }
  const payments = paymentsOf(entries, billing, position.owed);
  if (payments.length > 0) fail(`The client already paid this. Cancel the payment first: ${namesOf(payments)}.`, 'entry');
}

/** { entry, reason, date }: posts the exact opposite of a billing or a collection. Progress billings go last one first. */
export async function cancelEntry(store, input, ctx) {
  const { id, data } = await find(store, 'projectEntry', input.entry, 'Choose the entry to cancel.', 'entry');
  if (['Contract', 'Variation'].includes(data.Kind)) fail('A contract or a variation order is changed by another variation order.', 'entry');
  if (data.Kind === 'Cancel') fail('This entry is itself a cancellation.', 'entry');
  const reason = needText(input.reason, 'Write the reason.', 'reason');
  const at = await open(store, { ...input, project: data.Project }, ctx, { of: data });
  if (at.entries.some((entry) => entry.data.Cancels === id)) fail('This entry was already cancelled.', 'entry');
  refuseStanding(at, { id, data });
  if (at.date < data.BusinessDate) fail('It cannot be cancelled on a date before it was posted.', 'date');
  const turned = Object.fromEntries(OPPOSITE.filter((field) => data[field]).map((field) => [field, amount(data[field]).neg().toNumber()]));
  const step = entryStep(ctx, at, {
    Kind: 'Cancel', Cancels: id, Description: `Cancels ${data.Number}: ${reason}`, GrossToDate: data.PreviousGross, PreviousGross: data.GrossToDate,
    RetentionRate: data.RetentionRate, VatRate: data.VatRate, MethodKind: data.MethodKind, Pays: data.Pays, ...turned,
    Shift: await drawerFor(store, ctx, { means: data.MethodKind, date: at.date, of: data }),
  });
  return command(ctx, input, [step], { id: step.id });
}
