import { isDay } from '../../../shell/dates.mjs';
import { contractItems, entriesOf, percentsOf, positionOf } from '../position.mjs';
import { command, create, fail, find, findProject, needText, stateText, textOf, transition } from './common.mjs';

/** { name, customer: { id } or { LastName, FirstName, Company, Phone, Address }, location, scope, startDate, targetDate } */
export async function createProject(store, input, ctx) {
  const name = needText(input.name, 'Write the name of the project.', 'name');
  for (const field of ['startDate', 'targetDate']) if (input[field] && !isDay(input[field])) fail('Choose the date.', field);
  const id = ctx.id();
  const steps = [];
  let customer = null;
  if (input.customer?.id) customer = await find(store, 'customer', input.customer.id, 'Choose the client.', 'customer');
  else if (input.customer) {
    needText(input.customer.LastName, 'Write the name of the client.', 'customer');
    customer = { id: ctx.id(), data: input.customer };
    steps.push(create('customer', customer.id, input.customer));
  }
  const { FirstName, LastName, Company } = customer?.data ?? {};
  const clientName = textOf(Company) || [FirstName, LastName].filter(Boolean).join(' ');
  steps.push(create('project', id, { Name: name, Customer: customer?.id, ClientName: clientName, Location: input.location, Scope: input.scope, StartDate: input.startDate, TargetDate: input.targetDate }));
  return command(ctx, input, steps, { id, customer: customer?.id ?? null });
}

async function inState(store, id, states) {
  const project = await findProject(store, id);
  if (!states.includes(project.state)) fail(`${stateText(project)}.`, 'project');
  return project;
}

/** { project, date }: the work is finished, so the retention may be released. */
export async function completeProject(store, input, ctx) {
  const project = await inState(store, input.project, ['Ongoing']);
  const date = input.date ?? ctx.businessDate;
  if (!isDay(date)) fail('Choose the date.', 'date');
  const [items, entries] = await Promise.all([contractItems(store, project.id), entriesOf(store, project.id)]);
  const percents = percentsOf(entries);
  const unfinished = items.filter((item) => (percents.get(item.id) ?? 0) < 100).length;
  const warnings = unfinished > 0 ? [`${unfinished} work items are not yet billed at 100 percent.`] : [];
  return command(ctx, input, [transition(project.id, 'Complete', { CompletedOn: date })], { id: project.id, warnings });
}

/** { project, reason }: work goes on after all. */
export async function resumeProject(store, input, ctx) {
  const project = await inState(store, input.project, ['Completed']);
  return command(ctx, input, [transition(project.id, 'Resume', { EndReason: needText(input.reason, 'Write the reason.', 'reason') })], { id: project.id });
}

/** { project }: nothing more is posted to it. */
export async function closeProject(store, input, ctx) {
  const project = await inState(store, input.project, ['Completed']);
  const { owed, retentionHeld, advanceLeft } = positionOf(await entriesOf(store, project.id));
  if (!owed.isZero()) fail(`The client still owes ${owed.toFixed(2)}.`, 'project');
  if (!retentionHeld.isZero()) fail(`Retention of ${retentionHeld.toFixed(2)} is not released yet.`, 'project');
  if (!advanceLeft.isZero()) fail(`${advanceLeft.toFixed(2)} of the advance is not recovered yet.`, 'project');
  return command(ctx, input, [transition(project.id, 'Close')], { id: project.id });
}

/** { project, reason }: the bid was not won. */
export async function loseProject(store, input, ctx) {
  const project = await inState(store, input.project, ['Bidding']);
  return command(ctx, input, [transition(project.id, 'Lose', { EndReason: needText(input.reason, 'Write the reason.', 'reason') })], { id: project.id });
}
