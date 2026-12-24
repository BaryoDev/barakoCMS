// The day's journal of the projects. It compares what the day's entries come to with what was already posted, so running
// it again after a late cost posts only the difference.
import { CODES, MEANS } from '../../books/chart.mjs';
import { journalStep } from '../../books/commands/entries.mjs';
import { ZERO, amount, compare, fail, openDate } from './common.mjs';
import { isDay } from '../../../shell/dates.mjs';

const COST_ACCOUNTS = {
  Material: CODES.projectMaterials, Labour: CODES.projectLabour, Equipment: CODES.projectEquipment, Subcontract: CODES.projectSubcontract, Other: CODES.projectCost,
};
const PAID_FROM = { Cash: CODES.cash, Bank: CODES.bank, EWallet: CODES.eWallet, Payable: CODES.payable, Wages: CODES.wagesPayable, Stock: CODES.inventory };

export const sourceOf = (date) => `construction:${date}`;

/** Debits above zero, credits below, for one entry between contractor and client. */
export function entryAmounts({ Kind, MethodKind, Vat, Income, Retention, Recovery, Advance, Release, NetBilled, Collected, Withheld }) {
  if (Kind === 'Contract' || Kind === 'Variation') return [];
  return [
    [CODES.receivable, amount(NetBilled)], [CODES.retentionReceivable, amount(Retention).sub(amount(Release))],
    [CODES.advancesFromClients, amount(Recovery).sub(amount(Advance))], [CODES.projectIncome, amount(Income).neg()], [CODES.outputVat, amount(Vat).neg()],
    [MEANS[MethodKind] ?? CODES.cash, amount(Collected)], [CODES.withholdingCredit, amount(Withheld)],
    [CODES.receivable, amount(Collected).add(amount(Withheld)).neg()],
  ];
}

export const costAmounts = ({ Kind, PaidFrom, Cost, InputVat, Paid }) => [
  [COST_ACCOUNTS[Kind], amount(Cost)], [CODES.inputVat, amount(InputVat)], [PAID_FROM[PaidFrom], amount(Paid).neg()],
];

/** Debits and credits by account and project of everything posted to the projects on a day. */
export function dayAmounts(entries, costs) {
  const sums = new Map();
  const add = (project, pairs) => {
    for (const [account, value] of pairs) if (!value.isZero()) bump(sums, account, project, value.cmp(ZERO) > 0 ? value : ZERO, value.cmp(ZERO) < 0 ? value.neg() : ZERO);
  };
  for (const { data } of entries) add(data.Project, entryAmounts(data));
  for (const { data } of costs) add(data.Project, costAmounts(data));
  return sums;
}

function bump(sums, account, project, debit, credit) {
  const key = `${account} ${project ?? ''}`;
  const held = sums.get(key) ?? { account, project, debit: ZERO, credit: ZERO };
  sums.set(key, { ...held, debit: held.debit.add(debit), credit: held.credit.add(credit) });
}

export function leftToPost(wanted, journals) {
  const left = new Map(wanted);
  for (const { data } of journals) for (const line of data.Lines) bump(left, line.Account, line.Project, amount(line.Debit).neg(), amount(line.Credit).neg());
  return [...left.values()].sort((a, b) => compare(a.account, b.account) || compare(a.project ?? '', b.project ?? '')).flatMap(({ account, project, debit, credit }) => {
    const sides = [debit.max(ZERO).add(credit.neg().max(ZERO)), credit.max(ZERO).add(debit.neg().max(ZERO))];
    const more = project ? { Project: project } : {};
    return [...(sides[0].isZero() ? [] : [{ Account: account, Debit: sides[0], Credit: ZERO, ...more }]), ...(sides[1].isZero() ? [] : [{ Account: account, Debit: ZERO, Credit: sides[1], ...more }])];
  });
}

/** { date, look }: `look` also works out a day of a closed month, which can no longer be saved. When nothing is left to post, `steps` is empty and `result.posted` is false. */
export async function postDay(store, input, ctx) {
  const date = input.date ?? ctx.businessDate;
  if (!isDay(date)) fail('Choose the date.', 'date');
  const [entries, costs, journals] = await Promise.all([
    store.list('projectEntry', { where: { BusinessDate: date } }), store.list('projectCost', { where: { BusinessDate: date } }), store.list('journal', { where: { SourceId: sourceOf(date) } }),
  ]);
  const lines = leftToPost(dayAmounts(entries, costs), journals);
  if (lines.length === 0) return { steps: [], key: input.key ?? ctx.id(), result: { id: null, posted: false, date, warnings: [] } };
  if (!input.look) await openDate(store, { date }, ctx);
  const id = ctx.id();
  const step = journalStep(id, { date, key: `${sourceOf(date)}:${journals.length + 1}`, origin: 'Project', sourceId: sourceOf(date), description: `Projects, ${date}`, lines });
  return { steps: [step], key: input.key ?? ctx.id(), result: { id, posted: true, date, warnings: [] } };
}
