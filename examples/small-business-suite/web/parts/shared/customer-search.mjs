// The search for a customer in a SearchPicker, the company before the person.
import { matchOptions, useMemo } from '../../shell/kit.mjs';
import { NEWEST, findCustomers } from './find-customers.mjs';

const personOf = ({ FirstName, LastName }) => [FirstName, LastName].filter(Boolean).join(' ');

export const customerOption = ({ id, data }) => ({ id, title: data.Company || personOf(data), sub: [data.Company && personOf(data), data.Phone, data.Address].filter(Boolean).join(', '), search: data.LastName });

const optionsOf = (customers) => customers.map(customerOption).sort((a, b) => a.title.localeCompare(b.title));

/** Looks a customer up as soon as the list is read. With the list as options, Enter pressed before that would offer to add somebody who is in it. */
export function useCustomerSearch(store) {
  return useMemo(() => {
    let read = null;
    return async (text) => {
      read ??= store.list('customer', { state: 'Active', limit: NEWEST });
      try {
        const newest = await read;
        // Somebody who was added long ago is not in memory, and offering to add them again would make a second entry.
        const older = newest.capped ? await findCustomers(store, text) : [];
        return matchOptions(optionsOf([...new Map([...newest, ...older].map((entry) => [entry.id, entry])).values()]), text);
      } catch (error) { read = null; throw error; }
    };
  }, [store]);
}
