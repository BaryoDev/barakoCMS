// Charging a sale to the room of a guest: offered only where the business has rooms, and only while the server can say who is still staying.
import { html, Notice, SearchPicker, useLoad } from '../../../shell/kit.mjs';
import { TO_ROOM } from '../commands/money.mjs';
import { guestsInHouse, hasRooms } from '../commands/room-charge.mjs';

export const TO_ROOM_CHOICE = { ...TO_ROOM, id: TO_ROOM.Kind };

export const sellsToRooms = (store, ctx) => hasRooms(store) && (ctx.tenant?.parts ?? ['hotel']).includes('hotel');
export const isCutOff = (store) => store.status?.online === false;

const labelOf = ({ rooms, guest }) => [rooms.length > 0 && `Room ${rooms.join(', ')}`, guest].filter(Boolean).join(', ');

export function RoomField({ store, ctx, form }) {
  const read = useLoad(() => guestsInHouse(store, { date: ctx.businessDate }), [store]);
  const options = (read.value ?? []).map((row) => ({ id: row.booking, title: labelOf(row), sub: `Booking ${row.number ?? ''}`, search: row.rooms.join(' ') }));
  if (read.error) return html`<${Notice} tone="bad" title="The list of guests did not open">${read.error.message}<//>`;
  if (read.value && options.length === 0) return html`<${Notice} tone="wait" title="No guest is staying now">Choose another way to pay.<//>`;
  const { error } = form.field('booking');
  return html`<${SearchPicker} label="Room or guest" required autoFocus value=${form.values.booking} error=${error} options=${options} placeholder="Room number or name"
    onValue=${(booking) => form.set({ booking, guest: options.find((o) => o.id === booking)?.title ?? '' })} hint="The amount goes on the bill of the guest, who pays it with the stay." />`;
}
