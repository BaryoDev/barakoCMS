import { html, TextInput, MoneyInput, QuantityInput, Select, Checkbox, Columns, Notice, dec } from '../../../shell/kit.mjs';
import { priceNote } from './notes.mjs';
import { SetupList } from './setup-list.mjs';

const amount = (text) => (text === '' || text === undefined || text === null ? undefined : dec(text).toNumber());
const shown = (x) => (x === undefined || x === null ? '' : dec(x).toFixed(2));
const same = (a, b) => String(a ?? '').trim().toLowerCase() === String(b ?? '').trim().toLowerCase();
const nameOf = (list, id) => list?.find((x) => x.id === id)?.Name ?? '';

const rates = {
  type: 'roomRate', title: 'Room prices', one: 'a price', intro: 'What each type of room costs for one night, or for one day in a function room.', lists: ['roomType'], sort: 'RoomType',
  columns: ({ roomType }) => [
    { key: 'RoomType', title: 'Type of room and price', value: (r) => `${nameOf(roomType, r.RoomType)}, ${r.Name}` }, { key: 'RoomOnly', title: 'Room only', type: 'money' }, { key: 'WithBreakfast', title: 'With breakfast', type: 'money' },
    { key: 'ExtraBed', title: 'Extra bed', type: 'money' }, { key: 'ExtraBreakfast', title: 'Extra breakfast', type: 'money' }, { key: 'DefaultFor', title: 'Used first', value: (r) => (r.DefaultFor ? 'Yes' : '') }],
  toForm: (r) => ({ RoomType: r?.RoomType ?? '', Name: r?.Name ?? 'Standard', RoomOnly: shown(r?.RoomOnly), WithBreakfast: shown(r?.WithBreakfast), ExtraBed: shown(r?.ExtraBed), ExtraBreakfast: shown(r?.ExtraBreakfast), first: Boolean(r?.DefaultFor), use: !r?.Inactive }),
  toData: (v) => ({ RoomType: v.RoomType, Name: v.Name.trim(), RoomOnly: amount(v.RoomOnly), WithBreakfast: amount(v.WithBreakfast), ExtraBed: amount(v.ExtraBed), ExtraBreakfast: amount(v.ExtraBreakfast), DefaultFor: v.first ? v.RoomType : undefined, Inactive: !v.use }),
  check: (v, { all }) => {
    const others = all.filter((r) => r.RoomType === v.RoomType);
    return {
      Name: others.some((r) => same(r.Name, v.Name)) && 'This type of room already has a price with this name.',
      first: v.first && others.some((r) => r.DefaultFor) && `The price ${others.find((r) => r.DefaultFor).Name} is used first now. Take the mark off there, then put it here.`,
    };
  },
  fields: (form, { roomType }) => html`
    <${Columns} min=${200}><${Select} label="Type of room" required options=${roomType.map((t) => ({ value: t.id, label: t.Name }))} ...${form.field('RoomType')} /><${TextInput} label="Price name" required ...${form.field('Name')} /><//>
    <${Columns} min=${200}>
      <${MoneyInput} label="Room only" min="0" required ...${form.field('RoomOnly')} /><${MoneyInput} label="With breakfast" min="0" ...${form.field('WithBreakfast')} />
      <${MoneyInput} label="Extra bed" min="0" ...${form.field('ExtraBed')} /><${MoneyInput} label="Extra breakfast" min="0" ...${form.field('ExtraBreakfast')} /><//>
    <${Checkbox} label="Use this price first" hint="New bookings start with this price for this type of room." ...${form.field('first')} />
    <${Checkbox} label="This price is in use" ...${form.field('use')} />`,
  saved: ({ store, ctx, entry, data, lists }) => entry && priceNote(store, ctx, { subject: `${nameOf(lists.roomType, data.RoomType)}, ${data.Name}`, id: entry.id, from: entry.data.RoomOnly, to: data.RoomOnly }),
  note: (value) => {
    const without = value?.lists.roomType.filter((t) => !value.entries.some((r) => r.data.RoomType === t.id && !r.data.Inactive)) ?? [];
    return without.length > 0 && html`<${Notice} tone="wait" title=${`No price yet: ${without.map((t) => t.Name).join(', ')}`}>Rooms of this type cannot be booked before they have a price.<//>`;
  },
};
const packages = {
  type: 'hotelPackage', title: 'Packages', one: 'a package', intro: 'Parties and events sold at one price.', sort: 'Name',
  columns: () => [{ key: 'Name', title: 'Package' }, { key: 'Price', title: 'Price', type: 'money' }, { key: 'GuestsIncluded', title: 'Guests in the price', type: 'number' }, { key: 'ExtraGuestPrice', title: 'Each extra guest', type: 'money' }, { key: 'Inclusions', title: 'What is included', wrap: true }],
  toForm: (r) => ({ Name: r?.Name ?? '', Price: shown(r?.Price), GuestsIncluded: String(r?.GuestsIncluded ?? ''), ExtraGuestPrice: shown(r?.ExtraGuestPrice), Inclusions: r?.Inclusions ?? '', use: !r?.Inactive }),
  toData: (v) => ({ Name: v.Name.trim(), Price: amount(v.Price), GuestsIncluded: amount(v.GuestsIncluded), ExtraGuestPrice: amount(v.ExtraGuestPrice), Inclusions: v.Inclusions.trim(), Inactive: !v.use }),
  check: (v, { all }) => ({ Name: all.some((r) => same(r.Name, v.Name)) && 'Another package has this name.' }),
  fields: (form) => html`<${TextInput} label="Name" required ...${form.field('Name')} />
    <${Columns} min=${200}><${MoneyInput} label="Price" min="0" required ...${form.field('Price')} /><${QuantityInput} label="Guests in the price" places=${0} ...${form.field('GuestsIncluded')} /><${MoneyInput} label="Each extra guest" min="0" ...${form.field('ExtraGuestPrice')} /><//>
    <${TextInput} label="What is included" multiline ...${form.field('Inclusions')} /><${Checkbox} label="This package is in use" ...${form.field('use')} />`,
};
const agents = {
  type: 'agent', title: 'Agents', one: 'an agent', intro: 'People and companies who send guests, and what they earn on the room charges.', sort: 'Name',
  columns: () => [{ key: 'Name', title: 'Agent' }, { key: 'Percent', title: 'Percent', type: 'number' }, { key: 'Amount', title: 'Fixed amount', type: 'money' }, { key: 'Phone', title: 'Phone' }],
  toForm: (r) => ({ Name: r?.Name ?? '', Percent: String(r?.Percent ?? ''), Amount: shown(r?.Amount), Phone: r?.Phone ?? '' }),
  toData: (v) => ({ Name: v.Name.trim(), Percent: amount(v.Percent), Amount: amount(v.Amount), Phone: v.Phone.trim() }),
  check: (v, { all }) => ({ Name: all.some((r) => same(r.Name, v.Name)) && 'Another agent has this name.' }),
  fields: (form) => html`<${TextInput} label="Name" required ...${form.field('Name')} />
    <${Columns} min=${200}><${QuantityInput} label="Percent of the room charges" unit="%" places=${2} max="100" ...${form.field('Percent')} /><${MoneyInput} label="Fixed amount for each booking" min="0" ...${form.field('Amount')} /><//>
    <${TextInput} label="Phone" type="tel" ...${form.field('Phone')} />
    <p class="hint">A change counts for new bookings only. Bookings already made keep what was agreed.</p>`,
};

export const SetupRates = (props) => html`<${SetupList} ...${props} ...${rates} />`;
export const SetupPackages = (props) => html`<${SetupList} ...${props} ...${packages} />`;
export const SetupAgents = (props) => html`<${SetupList} ...${props} ...${agents} />`;
