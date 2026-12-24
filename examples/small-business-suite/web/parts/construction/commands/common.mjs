import { find } from '../../books/commands/common.mjs';

export * from '../../books/commands/common.mjs';

export const findProject = (store, id) => find(store, 'project', id, 'Choose a project.', 'project');

const STATES = { Bidding: 'still being bid', Ongoing: 'ongoing', Completed: 'completed', Closed: 'closed', Lost: 'marked as lost' };
export const stateText = (project) => `${project.data.Name} is ${STATES[project.state] ?? project.state}`;

/** The VAT rate in force on a date: zero for a business that is not VAT registered. */
export async function vatRateOn(store, date) {
  const settings = (await store.list('taxSetting')).map(({ data }) => data).filter((data) => data.EffectiveFrom <= date);
  const inForce = settings.sort((a, b) => (a.EffectiveFrom < b.EffectiveFrom ? 1 : -1))[0];
  return inForce?.VatRegistered ? inForce.VatRate : 0;
}
