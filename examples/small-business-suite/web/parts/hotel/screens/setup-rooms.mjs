import { html, Screen, Tabs, TextInput, QuantityInput, Select, Choice, Checkbox, Columns, useKept } from '../../../shell/kit.mjs';
import { flat } from './common.mjs';
import { PriceGaps } from './price-gaps.mjs';
import { SetupList } from './setup-list.mjs';

const whole = (text) => (text === '' || text === undefined ? undefined : Number(text));
const text = (x) => (x === undefined || x === null ? '' : String(x));
const nameOf = (list, id) => list?.find((x) => x.id === id)?.Name ?? '';
const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();

const rooms = {
  type: 'room', title: 'Rooms', one: 'a room', lists: ['roomType'], sort: 'Code',
  columns: ({ roomType }) => [
    { key: 'Code', title: 'Room' }, { key: 'RoomType', title: 'Type', value: (r) => nameOf(roomType, r.RoomType) }, { key: 'Floor', title: 'Floor' }, { key: 'Sort', title: 'Order', type: 'number' }, { key: 'Notes', title: 'Notes', wrap: true }],
  toForm: (r) => ({ Code: r?.Code ?? '', RoomType: r?.RoomType ?? '', Floor: r?.Floor ?? '', Sort: text(r?.Sort), Notes: r?.Notes ?? '', use: !r?.Inactive }),
  toData: (v) => ({ Code: v.Code.trim(), RoomType: v.RoomType, Floor: v.Floor.trim(), Sort: whole(v.Sort), Notes: v.Notes.trim(), Inactive: !v.use }),
  check: (v, { all }) => ({ Code: all.some((r) => same(r.Code, v.Code)) && 'Another room has this number.' }),
  fields: (form, { roomType }) => html`
    <${Columns} min=${200}><${TextInput} label="Room number or name" required ...${form.field('Code')} />
      <${Select} label="Type" required options=${roomType.map((t) => ({ value: t.id, label: t.Name }))} ...${form.field('RoomType')} />
      <${TextInput} label="Floor" ...${form.field('Floor')} /><${QuantityInput} label="Order in lists" places=${0} hint="A lower number comes first." ...${form.field('Sort')} /><//>
    <${TextInput} label="Notes" multiline ...${form.field('Notes')} />
    <${Checkbox} label="This room is in use" hint="A room that is not in use cannot be booked. Its past bookings stay." ...${form.field('use')} />`,
};

const types = {
  type: 'roomType', title: 'Types of room', one: 'a type of room', sort: 'Sort', lists: ['roomRate'],
  note: (value) => value && html`<${PriceGaps} types=${value.entries.map(flat)} rates=${value.lists.roomRate} />`,
  columns: () => [{ key: 'Name', title: 'Type' }, { key: 'Use', title: 'For', value: (r) => (r.Use === 'Function' ? 'Functions' : 'Guests') }, { key: 'Capacity', title: 'Places', type: 'number' }, { key: 'Sort', title: 'Order', type: 'number' }, { key: 'Description', title: 'Description', wrap: true }],
  toForm: (r) => ({ Name: r?.Name ?? '', Use: r?.Use ?? 'Guest', Capacity: text(r?.Capacity), Sort: text(r?.Sort), Description: r?.Description ?? '' }),
  toData: (v) => ({ Name: v.Name.trim(), Use: v.Use, Capacity: whole(v.Capacity), Sort: whole(v.Sort), Description: v.Description.trim() }),
  check: (v, { all }) => ({ Name: all.some((r) => same(r.Name, v.Name)) && 'Another type has this name.' }),
  fields: (form) => html`
    <${TextInput} label="Name" required placeholder="Twin room" ...${form.field('Name')} />
    <${Choice} label="Used for" options=${[{ value: 'Guest', label: 'Guests who stay' }, { value: 'Function', label: 'Functions' }]} ...${form.field('Use')} />
    <${Columns} min=${200}><${QuantityInput} label="How many people it holds" places=${0} ...${form.field('Capacity')} /><${QuantityInput} label="Order in lists" places=${0} ...${form.field('Sort')} /><//>
    <${TextInput} label="Description" multiline ...${form.field('Description')} />`,
};

export function SetupRooms(props) {
  const [tab, setTab] = useKept('tab', 'rooms');
  const shown = tab === 'rooms' ? rooms : types;
  return html`<${Screen} title="Rooms" sub="The rooms you sell and their types. Prices are under Room prices.">
    <${Tabs} label="Rooms" value=${tab} onValue=${setTab} tabs=${[{ id: 'rooms', title: 'Rooms' }, { id: 'types', title: 'Types of room' }]}><${SetupList} key=${tab} embedded ...${props} ...${shown} /><//>
  <//>`;
}
