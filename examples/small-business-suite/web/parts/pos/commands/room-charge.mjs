// A sale charged to a room. The sale keeps the goods, the VAT and the discounts; the bill of the guest gets one line with the amount, and the guest
// pays it with the stay. The server takes that line only for the amount the sale was charged with, and voids it only with the sale.
import { addDays, create, fail, isBlank, listAll, stored, sumOf, transition } from '../../inventory/commands/common.mjs';
import { loadSale } from './money.mjs';

export const hasRooms = (store) => Boolean(store.definition('booking'));

/** Who can be charged now: [{ booking, number, guest, rooms: [code] }], by room. */
export async function guestsInHouse(store, { date }) {
  const [bookings, nights, rooms] = await Promise.all([
    listAll(store, 'booking', { where: { Staying: true }, state: 'InHouse' }), listAll(store, 'roomNight', { where: { Night: { gte: addDays(date, -1), lte: date } }, state: 'Held' }), listAll(store, 'room'),
  ]);
  const codes = new Map(rooms.map((room) => [room.id, room.Code]));
  const roomsOf = (booking) => [...new Set(nights.filter((night) => night.Booking === booking).map((night) => codes.get(night.Room)))].filter(Boolean).sort();
  return bookings.map(({ id, Number: number, GuestName }) => ({ booking: id, number, guest: GuestName, rooms: roomsOf(id) }))
    .sort((a, b) => (a.rooms[0] ?? '~').localeCompare(b.rooms[0] ?? '~', 'en', { numeric: true }));
}

const isToRoom = ({ method }) => method.Kind === 'ToRoom';

/** Fails before anything is saved when a payment names no guest who can still be charged. Two guests cannot share one sale. */
export async function checkRoom(store, paid) {
  const [first, second] = paid.filter(isToRoom);
  if (!first) return;
  if (second) fail('One sale can be charged to one room only. Choose another way to pay the rest.', 'method');
  if (isBlank(first.payment.booking)) fail('Choose the room and the guest.', 'booking');
  if (store.status?.online === false) fail('Charging a room needs the internet, because the guest may be checking out now. Choose another way to pay.', 'method');
  if (!await isStaying(store, first.payment.booking)) fail('Only a guest who is staying now can be charged on the room.', 'booking');
}

const isStaying = async (store, booking) => (await store.get(booking))?.state === 'InHouse';

/** The line on the bill for the payments of a sale or a return that went to a room. The server adds the number of the sale to the text. */
export function billSteps(at, shift, payments, sale) {
  const own = payments.map((step) => step.data).filter((data) => data.MethodKind === 'ToRoom');
  if (own.length === 0) return [];
  const isBack = own[0].Kind === 'Refund';
  const amount = sumOf(own, 'Amount');
  const id = at.id();
  return [create('folioLine', id, {
    Booking: own[0].ToBill, Sale: sale, Kind: isBack ? 'Deduction' : 'Restaurant', Description: isBack ? 'Goods taken back at the till,' : 'From the till, sale', Qty: 1, UnitPrice: stored(isBack ? amount.neg() : amount),
    PriceIncludesVat: true, VatRate: 0, DiscountKind: 'None', BusinessDate: shift.BusinessDate, MadeOn: shift.BusinessDate, Shift: shift.id, Key: id,
  })];
}

/** What of these payments still stands on the bill of a guest who has not left, so that it is taken off there and not given back in money. */
export async function stillOnBill(store, sources) {
  const charged = sources.filter((source) => source.MethodKind === 'ToRoom');
  return charged.length > 0 && await isStaying(store, charged[0].ToBill) ? charged : [];
}

/** Takes the charge of a voided sale off the bill. */
export async function offTheBill(store, sale, reason) {
  const { payments } = await loadSale(store, sale.id);
  const [charged] = payments.filter((p) => p.MethodKind === 'ToRoom' && p.state === 'Posted');
  if (!charged) return [];
  if (!await isStaying(store, charged.ToBill)) fail('The guest has already paid this with the stay. Take the goods back instead.', 'sale');
  const lines = await listAll(store, 'folioLine', { where: { Sale: sale.id }, state: 'Posted' });
  return lines.map((line) => transition(line.id, 'Void', { VoidReason: reason, EndedOn: sale.BusinessDate }));
}
