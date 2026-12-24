import { fail, find, taxOn } from '../../books/commands/common.mjs';

export * from '../../books/commands/common.mjs';

export const findProject = (store, id) => find(store, 'project', id, 'Choose a project.', 'project');

const STATES = { Bidding: 'still being bid', Ongoing: 'ongoing', Completed: 'completed', Closed: 'closed', Lost: 'marked as lost' };
export const stateText = (project) => `${project.data.Name} is ${STATES[project.state] ?? project.state}`;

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
