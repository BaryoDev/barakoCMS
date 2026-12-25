// What a stay looks like on its new dates, worked out by the number of each night: the first night stays the first one, with its price, its discount
// and its extra beds, whether the old and the new dates have days in common or not.
import { addDays, dayText, daysBetween, dec, fail, groupBy, isBlank, today } from './common.mjs';
import { DISCOUNT_FIELDS } from './discounts.mjs';
import { linesOf } from './history.mjs';
import { following, standing } from './lines.mjs';
import { madeFrom } from './deductions.mjs';
import { roomLineText } from './booking.mjs';
import { defaultRate, nightsOf, priceOn, rateFor, rateOfNight } from './rooms.mjs';
import { nightlyCharges } from './stay.mjs';

const IS_ROOM = ['Room', 'Function'];
const BY_KIND = [...IS_ROOM, 'ExtraBed', 'ExtraBreakfast'];
export const noGuests = (room, day) => `${room ? `Room ${room.Code}` : 'The function room'} would be used on ${dayText(day)}, when the guests are not here. Move or take off this room first.`;

/**
 * The nights of one room: { room, own: [{ night, day }], more: [day] }. `day` is where that night goes, or null when the stay has it no longer. `more`
 * are new nights, for a room that is there until the end. A hall beside the rooms moves with the arrival and gets no days of its own.
 */
export function placed(room, nights, was, wanted) {
  const by = daysBetween(was.arrival, wanted.arrival);
  const isHall = nights[0].isDay && !was.isHallOnly;
  const own = nights.map((night) => ({ night, day: addDays(night.Night, by) }));
  const outside = isHall && own.find(({ day }) => day < wanted.arrival || day > wanted.departure);
  if (outside) fail(noGuests(room, outside.day), 'room');
  const isLast = !isHall && nights.some((night) => night.Night === addDays(was.departure, -1));
  return {
    room, own: own.map((one) => (isHall || one.day < wanted.departure ? one : { ...one, day: null })),
    more: isLast ? nightsOf(addDays(was.departure, by), wanted.departure) : [],
  };
}

/** The charges of each night as a new line would take them: Map night -> [facts], the room first. */
async function chargesOf(store, folio, nights, rooms, ctx) {
  const byNight = groupBy(standing(folio.lines).filter((line) => line.RoomNight), 'RoomNight');
  const isCharged = (night) => (byNight.get(night.id) ?? []).some((line) => IS_ROOM.includes(line.Kind));
  const open = nights.filter((night) => !isCharged(night));
  const found = await nightlyCharges(store, open, open.map((night) => rooms.get(night.Room)), ctx);
  const roomFirst = (a, b) => BY_KIND.indexOf(a.Kind) - BY_KIND.indexOf(b.Kind);
  return new Map(nights.map((night) => [night.id, (found.get(night.id) ?? byNight.get(night.id).map((line) => following(line, ctx))).sort(roomFirst)]));
}

/** Whether two nights hold the same things for the same money. Then the one that is held already can stay. */
const contentOf = (folio, { rate, breakfast, charges }) => JSON.stringify([rate, Boolean(breakfast), charges.map((facts) => [
  facts.Kind, facts.Description, dec(facts.Qty).toNumber(), dec(facts.UnitPrice).toNumber(),
  ...DISCOUNT_FIELDS.filter((name) => name !== 'ApprovedBy').map((name) => (isBlank(facts[name]) || facts[name] === 'None' ? '' : String(facts[name]))),
  ...madeFrom(folio.lines, [{ id: facts.BasedOn }]).map((line) => `${line.Description} ${dec(line.Qty).mul(line.UnitPrice).toFixed(2)}`).sort(),
]).sort((a, b) => (String(a) < String(b) ? -1 : 1))]);

/**
 * { kept, dropped, fresh, nights: [{ room, number, from, to, night, held, charges }] }. `fresh` are the nights to take, and `held` is a night that
 * stays as it is on that day. input.listPrice takes every price from the list of today, input.keepPrice none.
 */
export async function planOf(store, input, ctx, { folio, own, rooms, was, wanted }) {
  const places = [...rooms.values()].map((room) => placed(room, own.filter((night) => night.Room === room.id), was, wanted));
  const charges = await chargesOf(store, folio, own, rooms, ctx);
  const nights = [];
  for (const { room, own: mine, more } of places) {
    const number = (day) => daysBetween(wanted.arrival, day) + 1;
    const now = new Map(mine.map(({ night }) => [night.Night, night]));
    const asHeld = (night) => contentOf(folio, { rate: night.Rate, breakfast: night.Breakfast, charges: charges.get(night.id) });
    for (const { night, day } of mine) {
      const one = { room, number: daysBetween(was.arrival, night.Night) + 1, from: night.Night, to: day, night, charges: charges.get(night.id) };
      if (day) Object.assign(one, await renewed(store, input, ctx, one));
      const there = now.get(day);
      const stays = there && contentOf(folio, { rate: one.rate.id, breakfast: night.Breakfast, charges: one.charges }) === asHeld(there);
      nights.push({ ...one, held: stays ? there : null });
    }
    for (const day of more) nights.push({ ...await usualNight(store, input, room, mine.at(-1).night), room, number: number(day), from: null, to: day, held: null });
  }
  const kept = new Set(nights.map((one) => one.held).filter(Boolean));
  return { nights, fresh: nights.filter((one) => one.to && !one.held), dropped: own.filter((night) => !kept.has(night)) };
}

const fits = (rate, room) => !rate.Inactive && rate.RoomType === room.RoomType;

async function rateNow(store, input, room, night) {
  if (!isBlank(input.rate)) return rateFor(store, room, input.rate);
  const rate = await rateOfNight(store, night);
  return input.listPrice && !fits(rate, room) ? defaultRate(store, room) : rate;
}

async function renewed(store, input, ctx, { room, night, charges }) {
  const rate = await rateNow(store, input, room, night);
  const about = { rate, room, breakfast: Boolean(night.Breakfast), fromList: Boolean(input.listPrice) || !isBlank(input.rate), keepPrice: Boolean(input.keepPrice) };
  return { rate, charges: charges.map((facts) => ({ ...facts, ...pricedNow(ctx, facts, about) })) };
}

/** A night at the list price is booked anew at the list of today. A price somebody agreed to, higher or lower, goes along. */
function pricedNow(ctx, facts, { rate, room, breakfast, fromList, keepPrice }) {
  const isRoom = IS_ROOM.includes(facts.Kind);
  const old = linesOf(ctx).get(facts.BasedOn);
  const listed = isRoom ? priceOn(rate, breakfast) : isBlank(rate[facts.Kind]) ? null : dec(rate[facts.Kind]);
  if (!listed || (keepPrice && !fromList)) return {};
  if (fromList) return { UnitPrice: listed.toNumber(), ...(isRoom && { Description: roomLineText(room, rate.Name, breakfast) }) };
  const wasListed = old?.AtList === 'yes' && (dec(old.UnitPrice).cmp(listed) <= 0 || dec(old.UnitPrice).eq(old.UsualPrice || 0));
  return wasListed ? { UnitPrice: listed.toNumber() } : {};
}

/** A night the stay did not have before: at the usual price, without what was agreed or added for another night. */
async function usualNight(store, input, room, last) {
  const old = await rateNow(store, input, room, last);
  const rate = fits(old, room) ? old : await defaultRate(store, room);
  const breakfast = Boolean(last.Breakfast) && !isBlank(rate.WithBreakfast);
  const line = { Kind: last.isDay ? 'Function' : 'Room', Room: room.id, Qty: 1, UnitPrice: priceOn(rate, breakfast).toNumber(), Description: roomLineText(room, rate.Name, breakfast) };
  return { rate, charges: [line], night: { ...last, Breakfast: breakfast } };
}

/**
 * The charges ordered for a day of the stay go with that day: [{ line, to, why }]. `why` says what keeps one where it is. With one room of several they
 * go along only when it is the hall they are for.
 */
export function datedCharges(folio, ctx, { own, after, was, wanted }) {
  const by = daysBetween(was.arrival, wanted.arrival);
  if (by === 0) return [];
  const others = folio.nights.filter((night) => !own.includes(night));
  if (others.length > 0 && !own.every((night) => night.isDay)) return [];
  const days = new Set(own.map((night) => night.Night).filter((day) => !others.some((night) => night.isDay && night.Night === day)));
  const held = new Set(after.map((night) => night.Night));
  return standing(folio.lines).filter((line) => !line.RoomNight && line.Kind !== 'Deduction' && days.has(line.BusinessDate)).map((line) => {
    const to = addDays(line.BusinessDate, by);
    const why = line.Sale ? 'till' : line.BusinessDate < today(ctx) ? 'posted' : held.has(to) ? '' : 'no day';
    return { line, to: why ? line.BusinessDate : to, why };
  });
}
