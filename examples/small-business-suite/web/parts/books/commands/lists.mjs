// The chart of accounts and the list of funds.
import { ACCOUNTS } from '../chart.mjs';
import { command, create, fail, needText } from './common.mjs';

const NORMAL = { Asset: 'Debit', Expense: 'Debit', Liability: 'Credit', Equity: 'Credit', Income: 'Credit' };

/** The step for every account of the starter chart that is not there yet. */
export async function chartSteps(store, ctx) {
  const held = new Set((await store.list('account')).map(({ data }) => data.Code));
  return ACCOUNTS.filter((account) => !held.has(account.Code)).map((account) => create('account', ctx.id(), account));
}

export async function setUpChart(store, input, ctx) {
  const steps = await chartSteps(store, ctx);
  if (steps.length === 0) fail('Every account of the starter chart is already there.');
  return command(ctx, input, steps, { added: steps.length });
}

/** { code, name, kind, normal, group } */
export async function addAccount(store, input, ctx) {
  const code = needText(input.code, 'Write the account code.', 'code');
  if (!NORMAL[input.kind]) fail('Choose the kind of account.', 'kind');
  if ((await store.list('account', { where: { Code: code } })).length > 0) fail(`The account ${code} is already there.`, 'code');
  const id = ctx.id();
  const data = { Code: code, Name: needText(input.name, 'Write the account name.', 'name'), Kind: input.kind, Normal: input.normal ?? NORMAL[input.kind], Group: input.group };
  return command(ctx, input, [create('account', id, data)], { id });
}

/** { code, name, kind: 'Restricted' or 'Unrestricted', purpose, giver } */
export async function addFund(store, input, ctx) {
  const code = needText(input.code, 'Write a short code for the fund.', 'code');
  if (!['Restricted', 'Unrestricted'].includes(input.kind)) fail('Say whether the giver restricted what this fund is for.', 'kind');
  if ((await store.list('fund', { where: { Code: code } })).length > 0) fail(`The fund ${code} is already there.`, 'code');
  const id = ctx.id();
  const data = { Code: code, Name: needText(input.name, 'Write the name of the fund.', 'name'), Kind: input.kind, Purpose: input.purpose, Giver: input.giver };
  return command(ctx, input, [create('fund', id, data)], { id });
}
