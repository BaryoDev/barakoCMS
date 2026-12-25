// What the registration card and the event contract print. The amounts come from the bill, never worked out again here.
import { addDays, cmp, dec, eventNameOf, listSome, loadFolio, stayOf, stored, sumOf } from '../commands/common.mjs';
import { isExtraGuests } from '../commands/charges.mjs';
import { customerNow } from '../commands/customers.mjs';
import { standing } from '../commands/lines.mjs';
import { owedOn } from '../commands/money.mjs';
import { byId, groupBy } from './reading.mjs';
import { withNames } from './shift.mjs';

async function paperOf(store, id, ctx) {
  const folio = await loadFolio(store, id);
  const lines = standing(folio.lines);
  const [customer, rooms, businesses] = await Promise.all([
    customerNow(store, folio.booking.Customer), byId(store, [...folio.nights.map((n) => n.Room), ...lines.map((l) => l.Room)]), listSome(store, 'business', { limit: 1 }),
  ]);
  const types = await byId(store, [...rooms.values()].map((r) => r.RoomType));
  const roomOf = (room) => ({ code: rooms.get(room)?.Code ?? '', type: types.get(rooms.get(room)?.RoomType)?.Name ?? '' });
  const { arrival, departure } = stayOf(folio);
  const Phone = customer && customer.id !== folio.booking.Customer && customer.Phone ? customer.Phone : folio.booking.Phone;
  return { folio, lines, roomOf, common: { business: businesses[0] ?? null, booking: { ...folio.booking, Phone, Arrival: arrival, Departure: departure }, customer, printedBy: ctx?.user?.name ?? '' } };
}

const less = (lines) => stored(['LessVat', 'StatutoryDiscount', 'OtherDiscount'].reduce((all, field) => all.add(sumOf(lines, field)), dec(0)));

/** { booking }: one row for each room with its nights, price, extras, what is taken off and total, and the house rules. */
export async function registrationCard(store, { booking }, ctx) {
  const { folio, lines, roomOf, common } = await paperOf(store, booking, ctx);
  const rooms = [...groupBy(folio.nights, 'Room')].map(([room, nights]) => {
    const held = new Set(nights.map((n) => n.id));
    const own = lines.filter((l) => held.has(l.RoomNight));
    const isMain = (l) => ['Room', 'Function'].includes(l.Kind);
    const days = nights.map((n) => n.Night).sort();
    const prices = own.filter(isMain).map((l) => ({ night: l.Night, price: l.UnitPrice }));
    return {
      room, ...roomOf(room), from: days[0], to: addDays(days.at(-1), 1), nights: days.length, isFunction: nights.every((n) => n.isDay), breakfast: nights.some((n) => n.Breakfast),
      // One price when all nights cost the same, otherwise the list of nights says it.
      price: new Set(prices.map((p) => p.price)).size === 1 ? prices[0].price : null, prices, extras: stored(sumOf(own.filter((l) => !isMain(l)), 'Gross')), discount: less(own), total: stored(sumOf(own, 'LineTotal')),
    };
  }).sort((a, b) => cmp(a.from, b.from) || cmp(a.code, b.code));
  return { ...common, checkedInAt: folio.booking.ActualIn ?? null, idShown: folio.booking.IdShown ?? '', rooms, discount: stored(sumOf(rooms, 'discount')), total: stored(sumOf(rooms, 'total')), houseRules: common.business?.HouseRules ?? '' };
}

const datesOf = (nights) => (nights.length === 0 ? null : { from: nights[0].Night, to: nights.at(-1).Night });

/** { booking }: packages with what is in them, function rooms by day, other charges, every payment, and what is left to pay. */
export async function eventContract(store, { booking }, ctx) {
  const { folio, lines, roomOf, common } = await paperOf(store, booking, ctx);
  const packs = await byId(store, lines.map((l) => l.Package));
  const row = (l) => ({ id: l.id, date: l.Night ?? l.BusinessDate, description: l.Description, qty: l.Qty, price: l.UnitPrice, total: stored(l.LineTotal) });
  const packages = lines.filter((l) => l.Kind === 'Package').map((l) => ({ ...row(l), inclusions: packs.get(l.Package)?.Inclusions ?? '', guestsIncluded: packs.get(l.Package)?.GuestsIncluded ?? null, isExtraGuests: isExtraGuests(l) }));
  const { charges, paid, depositHeld, balance } = owedOn(folio.lines, folio.payments);
  return {
    ...common, eventName: eventNameOf(folio), eventDates: datesOf(folio.nights.filter((night) => night.isDay)), guests: Number(folio.booking.Adults ?? 0) + Number(folio.booking.Children ?? 0), packages,
    functionRooms: lines.filter((l) => l.Kind === 'Function').map((l) => ({ ...row(l), ...roomOf(l.Room) })), others: lines.filter((l) => !['Package', 'Function'].includes(l.Kind)).map(row),
    payments: await withNames(store, folio.payments), totals: { charges: stored(charges), paid: stored(paid), depositHeld: stored(depositHeld), balance: stored(balance) }, terms: common.business?.EventTerms ?? '',
  };
}
