import { showDate, today } from '../../../shell/dates.mjs';
import { dateToUndo, fail, find, taxOn } from '../../books/commands/common.mjs';

export * from '../../books/commands/common.mjs';

export const findProject = (store, id) => find(store, 'project', id, 'Choose a project.', 'project');

const STATES = { Bidding: 'still being bid', Ongoing: 'ongoing', Completed: 'completed', Closed: 'closed', Lost: 'marked as lost' };
export const stateText = (project) => `${project.data.Name} is ${STATES[project.state] ?? project.state}`;

/** The server sets this on every new entry. Entries of earlier editions lack it and keep the VAT they were stored with, also when a server works it out again. */
export const VAT_FIRST = { VatFirst: 1 };

/** For a date that does not go into the books. What goes there is checked by pastDate. */
export function notAhead(ctx, date, message) {
  if (date > today(ctx.now)) fail(message, 'date');
}

/** The open shift that takes back the cash of an earlier entry: the one it went through, or the own open one when that is closed. Undefined for the cash box. */
async function shiftToUndo(store, ctx, of) {
  if (!of.Shift) return undefined;
  const earlier = await store.get(of.Shift);
  if (earlier?.state === 'Open') return earlier;
  const shift = ctx.shift && await store.get(ctx.shift);
  return shift?.state === 'Open' ? shift : fail('This cash went through a drawer whose shift is closed, so that report is final. Open a shift first, and its report shows the cash.', 'date');
}

/** The date that takes back an earlier entry. When nobody chose one it is that of the drawer the cash goes through, else today, but never before the entry. */
export async function undoDate(store, ctx, of, date) {
  const shift = await shiftToUndo(store, ctx, of);
  const day = shift?.data.BusinessDate ?? (of.BusinessDate > ctx.businessDate ? of.BusinessDate : ctx.businessDate);
  return dateToUndo(store, of.BusinessDate, { date: date ?? day }, ctx);
}

/** The drawer that cash of this date goes into or comes out of, or undefined for the cash box. `of` is the earlier entry it takes back. */
export async function drawerFor(store, ctx, { means, date, of }) {
  if (means !== 'Cash') return undefined;
  const shift = of ? await shiftToUndo(store, ctx, of) : ctx.shift && await store.get(ctx.shift);
  if (!shift) return undefined;
  const day = shift.data.BusinessDate;
  if (day !== date) fail(`Cash of this drawer has the date of its shift, ${showDate(day)}. Choose that date, or another way it was paid.`, 'date');
  return shift.id;
}

/** The VAT rate in force on a date: zero for a business that is not VAT registered. */
export async function vatRateOn(store, date) {
  const tax = await taxOn(store, date);
  return tax?.VatRegistered ? tax.VatRate : 0;
}

/** What an entry keeps of the VAT of its date, { VatRate, TaxSetting }: the rate the contract was signed with, and nothing while the business is not registered. */
export async function vatOfContract(store, project, date) {
  const agreed = project.data.VatRate ?? 0;
  if (agreed === 0) return { VatRate: 0 };
  const tax = await taxOn(store, date) ?? fail('Set the tax rates first, in Setup, Tax and discounts.');
  return { VatRate: tax.VatRegistered ? agreed : 0, TaxSetting: tax.id };
}
