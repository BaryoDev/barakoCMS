// Nights that are held for a guest and that nobody charged. A free night has a charge of 0, so that it is seen who agreed to it.
import { dayText, isBlank, listAll } from './common.mjs';
import { standing } from './lines.mjs';

const isRoom = (line) => ['Room', 'Function'].includes(line.Kind);

/** The nights without a room charge. Lines already read are looked at first; a charge can also be on the bill of somebody else who pays. */
export async function unchargedNights(store, nights, lines) {
  const charged = new Set(standing(lines).filter(isRoom).map((line) => line.RoomNight));
  const open = nights.filter((night) => night.state === 'Held' && night.Hold === 'Guest' && !isBlank(night.Booking) && !charged.has(night.id));
  const found = await Promise.all(open.map(async (night) => standing(await listAll(store, 'folioLine', { where: { RoomNight: night.id }, state: 'Posted' })).some(isRoom)));
  return open.filter((_, i) => !found[i]);
}

/** The same in words, with the number of the room. */
export async function unchargedText(store, nights) {
  const rooms = await Promise.all(nights.map((night) => store.get(night.Room)));
  return nights.map((night, i) => `The night of ${dayText(night.Night)} in room ${rooms[i]?.data.Code ?? ''} has no charge.`);
}
