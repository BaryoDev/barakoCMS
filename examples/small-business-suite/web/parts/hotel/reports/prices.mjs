// Prices nobody has to approve but an owner may want to look at: typed where no list has one, or lower than the price the hotel usually asks.
// It goes by the day a charge was written, so what is agreed today for a later stay is seen today. The usual price and the sign-in that wrote
// the charge are put on it by the server, so neither can be made up, and a later change of the price list does not change this list.
import { cmp, dec, isBlank, listAll, orZero, stored, sumOf } from '../commands/common.mjs';
import { stoodOn } from '../commands/history.mjs';
import { isReversal } from '../commands/lines.mjs';
import { unchargedOn } from '../commands/posting.mjs';
import { byId, groupBy, notMore, originsOf } from './reading.mjs';

const NEVER_LISTED = ['LateCheckOut', 'Restaurant', 'Other'];
const BY_THE_NIGHT = ['Room', 'Function', 'ExtraBed', 'ExtraBreakfast'];

const isTyped = (line) => NEVER_LISTED.includes(line.Kind) || (BY_THE_NIGHT.includes(line.Kind) && isBlank(line.RoomNight)) || (line.Kind === 'Item' && orZero(line.UsualPrice).isZero());
const isCheaper = (line) => orZero(line.UsualPrice).cmp(line.UnitPrice) > 0;
const below = (line) => orZero(line.UsualPrice).sub(line.UnitPrice);
/** The price was agreed for the charge before: it is not lower, or lower by no more than the usual one, as when a night loses its breakfast. */
const keptPrice = (line, old) => old.Kind === line.Kind && isCheaper(old) && notMore(line, old, ['Qty']) && (dec(line.UnitPrice).cmp(old.UnitPrice) >= 0 || below(line).cmp(below(old)) <= 0);
/** A correction that leaves the price as it was says nothing new when that price was agreed on an earlier day, whose list has it. */
const saysNothingNew = (line, old) => Boolean(old) && old.MadeOn < line.MadeOn && old.Kind === line.Kind && dec(line.UnitPrice).cmp(old.UnitPrice) >= 0;

async function nightsNobodyCharged(store, date) {
  const nights = await unchargedOn(store, date);
  const rooms = await byId(store, nights.map((night) => night.Room));
  return nights.map((night) => ({ id: night.id, Booking: night.Booking, number: night.booking.Number ?? '', guest: night.booking.GuestName, room: rooms.get(night.Room)?.Code ?? '', night: night.Night }))
    .sort((a, b) => cmp(a.room, b.room));
}

/**
 * { typed: [row], cheaper: [row], cheaperTotal, uncharged: [row] } for one business day. Charges alike on one bill are one row, with `count` and the
 * `first` night. uncharged holds the rooms that were slept in that night and that nobody charged.
 */
export async function unusualPrices(store, date, staff) {
  const written = await listAll(store, 'folioLine', { where: { MadeOn: date } });
  const lines = written.filter((line) => !isReversal(line) && !line.Sale && line.Kind !== 'Deduction' && stoodOn(line, date) && (isTyped(line) || isCheaper(line)));
  const before = await byId(store, lines.map((line) => line.Replaces));
  const shown = lines.filter((line) => !saysNothingNew(line, before.get(line.Replaces)));
  const [bookings, origins] = await Promise.all([byId(store, shown.map((line) => line.Booking)), originsOf(store, shown, keptPrice)]);
  const [bySignIn, byEntry] = [new Map(staff.map((p) => [p.UserId, p.Name])), new Map(staff.map((p) => [p.id, p.Name]))];
  // Who wrote the price and who approved it. A price of the list needs nobody, and a name on such a charge is there for its discount.
  const agreedOn = (line) => {
    const { EnteredBy, ApprovedBy, AtList } = origins.get(line.id);
    return { by: bySignIn.get(EnteredBy) ?? '', approvedBy: AtList ? '' : byEntry.get(ApprovedBy) ?? '', isListed: Boolean(AtList) };
  };
  const alike = groupBy(shown, (line) => [line.Booking, line.Kind, line.Room, line.Description, line.UnitPrice, line.UsualPrice, ...Object.values(agreedOn(line))].join('|'));
  const rows = [...alike.values()].map((same) => {
    const [line] = same.sort((a, b) => cmp(a.Night ?? a.BusinessDate, b.Night ?? b.BusinessDate));
    const booking = bookings.get(line.Booking);
    const usual = orZero(line.UsualPrice);
    const qty = sumOf(same, 'Qty');
    return {
      id: line.id, Booking: line.Booking, number: booking?.Number ?? '', guest: booking?.GuestName ?? '', kind: line.Kind, description: line.Description, first: line.Night ?? line.BusinessDate, count: same.length,
      qty: qty.toNumber(), price: line.UnitPrice, usual: usual.isZero() ? null : stored(usual), amount: stored(qty.mul(line.UnitPrice)), below: isCheaper(line) ? stored(usual.sub(line.UnitPrice).mul(qty)) : 0,
      ...agreedOn(line), at: line.createdAt, typed: isTyped(line),
    };
  }).sort((a, b) => cmp(a.at, b.at) || cmp(a.first, b.first) || cmp(a.description, b.description));
  const cheaper = rows.filter((row) => !row.typed);
  const uncharged = await nightsNobodyCharged(store, date);
  return { uncharged, typed: rows.filter((row) => row.typed), cheaper, cheaperTotal: stored(sumOf(cheaper, 'below')) };
}
