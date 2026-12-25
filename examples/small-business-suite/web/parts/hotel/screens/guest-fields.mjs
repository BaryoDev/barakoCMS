import { html, SearchPicker, TextInput, Columns, Stack, Button, Row, Notice, useMemo } from '../../../shell/kit.mjs';
import { useWhileReading } from '../../shared/while-reading.mjs';
import { guestName, useRows } from './common.mjs';

export const noGuest = { id: '', fresh: false, FirstName: '', LastName: '', Phone: '', Address: '' };

export const checkGuest = (g) => {
  if (g.fresh) return g.LastName.trim() ? '' : 'Type at least the last name.';
  return g.id ? '' : 'Choose a guest, or type a new name and add it.';
};

export const toCustomer = (g) => (g.fresh
  ? { FirstName: g.FirstName.trim(), LastName: g.LastName.trim(), Phone: g.Phone.trim(), ...(g.Address.trim() ? { Address: g.Address.trim() } : {}) }
  : { id: g.id });

/** "Reyes, Maria" and "Maria Reyes" are both how a name is said at the desk. */
export function splitName(text) {
  const typed = text.trim().replace(/\s+/g, ' ');
  if (typed.includes(',')) {
    const [LastName, FirstName] = typed.split(',').map((t) => t.trim());
    return { LastName, FirstName };
  }
  const at = typed.lastIndexOf(' ');
  return at < 0 ? { LastName: typed, FirstName: '' } : { LastName: typed.slice(at + 1), FirstName: typed.slice(0, at) };
}

export function useGuests(store) {
  const list = useRows(store, 'customer', { state: 'Active', limit: 5000 });
  const found = useMemo(() => list.rows
    .sort((a, b) => guestName(a).localeCompare(guestName(b)))
    .map((c) => ({ id: c.id, title: guestName(c), sub: [c.Phone, c.Address].filter(Boolean).join(', '), search: `${c.LastName ?? ''} ${c.Company ?? ''} ${c.IdNumber ?? ''}` })), [list.rows.length, list.loading]);
  return { options: found, find: useWhileReading(list), loading: list.loading, error: list.error };
}

const plain = (name) => String(name ?? '').trim().replace(/\s+/g, ' ').toLowerCase();

export function GuestFields({ value, onValue, error, guests }) {
  const g = value;
  const set = (patch) => onValue({ ...g, ...patch });
  const twins = g.fresh ? guests.options.filter((o) => plain(o.title) !== '' && plain(o.title) === plain(guestName(g))).slice(0, 3) : [];
  if (!g.fresh) {
    return html`<${SearchPicker} label="Guest" name="guest" required value=${g.id} onValue=${(id) => onValue({ ...noGuest, id })} options=${guests.options} find=${guests.find} error=${error}
      placeholder="Type a name or phone number" hint="Not in the list? Type the full name, then choose Add new guest."
      create=${{ label: 'Add new guest', onCreate: (text) => onValue({ ...noGuest, fresh: true, ...splitName(text) }) }} />`;
  }
  return html`<${Stack}>
    <${Columns} min=${200}>
      <${TextInput} label="First name" value=${g.FirstName} onValue=${(FirstName) => set({ FirstName })} />
      <${TextInput} label="Last name" name="guest" required value=${g.LastName} onValue=${(LastName) => set({ LastName })} error=${error} />
      <${TextInput} label="Phone" type="tel" value=${g.Phone} onValue=${(Phone) => set({ Phone })} />
    <//>
    ${twins.length > 0 && html`<${Notice} tone="wait" live title=${`${twins[0].title} is already on the list`}>
      Choose the entry if it is the same person. Go on typing if it is somebody else.
      <${Row}>${twins.map((t) => html`<${Button} key=${t.id} onClick=${() => onValue({ ...noGuest, id: t.id })}>${t.title}, ${t.sub || 'no phone number'}<//>`)}<//><//>`}
    <${Row}><${Button} quiet icon="search" onClick=${() => onValue(noGuest)}>Find an earlier guest instead<//><//>
  <//>`;
}
