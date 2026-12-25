import { html, SearchPicker, addDays, showDate, useLoad } from '../../../shell/kit.mjs';
import { plural } from './common.mjs';

export const useSuppliers = (store) => useLoad(async () => (await store.list('supplier')).map(({ id, data }) => ({ id, ...data })).sort((a, b) => a.Name.localeCompare(b.Name)), [store]);

/** Who is owed for a cost that is paid later, with the day it is due. `onNew` takes the name of one that is not in the list. */
export function SupplierPicker({ suppliers, date, onNew, value, hint, ...props }) {
  const rows = suppliers.value ?? [];
  const chosen = rows.find((row) => row.id === value);
  const terms = chosen?.TermsDays ?? 0;
  const due = chosen && date && `Due ${showDate(addDays(date, terms))}, ${terms ? `${plural(terms, 'day')} after this date` : 'on the same day'}.`;
  const options = rows.filter((row) => !row.Inactive || row.id === value).map((row) => ({ id: row.id, title: row.Name, sub: row.Phone ?? '' }));
  return html`<${SearchPicker} ...${props} value=${value} required placeholder="Type the name of the supplier" hint=${due || hint || 'It is owed to this supplier until it is paid.'} options=${options} create=${{ label: 'Add new supplier', onCreate: onNew }} />`;
}
