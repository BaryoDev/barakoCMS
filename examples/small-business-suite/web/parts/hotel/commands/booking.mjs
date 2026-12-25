import {
  STEP_LIMIT, addDays, amountFrom, command, countFrom, create, dayFrom, dayOf, dayText, dec, fail, getOne, isBlank, listAll, nowText, peso, stored, sumOf, today,
} from './common.mjs';
import { approval, billOf, lowerPrice, manualIn, note } from './approvals.mjs';
import { CUSTOMER_FIELDS, currentCustomer, customerIds, nameOf } from './customers.mjs';
import { choiceOf, chooseDiscount, discountsOf, isByLaw } from './discounts.mjs';
import { changeState, holdNight } from './history.mjs';
import { enterRooms } from './keys.mjs';
import { newLine, withRates } from './lines.mjs';
import { depositStep } from './payments.mjs';
import { MOST_NIGHTS, getRoom, mustBeFree, mustBeReady, nightsOf, priceOn, rateFor, staffOf } from './rooms.mjs';
import { taxTable } from './tax.mjs';

const SOURCES = ['WalkIn', 'Phone', 'Online', 'Agent', 'Other'];

// A night is held and charged, which is two steps, and one more for each kind of extra.
const stepsOf = ({ extraBeds, extraBreakfasts }) => 2 + (above(extraBeds) ? 1 : 0) + (above(extraBreakfasts) ? 1 : 0);
const above = (count) => Number(count || 0) > 0;
// The turn, the guest, the booking, a deposit, and a note with its approval.
const AROUND = 6;

/**
 * What to do when a booking is more than the store keeps in one save, or nothing when it fits: { rooms, arrival, departure, checkInNow, discount }. The rooms
 * and the days are enough for it, so a screen can say it before the rest is typed. The bill can then grow, because each room added is a save of its own.
 */
export function tooBig({ rooms, arrival, departure, checkInNow, discount }) {
  const nights = nightsOf(arrival, departure).length;
  const fits = (some, days) => some.length * days <= MOST_NIGHTS && AROUND + (discount ? 1 : 0) + (checkInNow ? 1 + some.length : 0) + days * some.reduce((all, room) => all + stepsOf(room), 0) <= STEP_LIMIT;
  if (rooms.length === 0 || fits(rooms, nights)) return '';
  const most = rooms.findLastIndex((_, i) => fits(rooms.slice(0, i + 1), nights)) + 1;
  if (most > 0) {
    const left = rooms.length - most;
    return `${rooms.length} rooms for ${nights} nights are too much to save at once. Save ${most} of the rooms first, then open the bill and add the other ${left === 1 ? 'room' : left} there.`;
  }
  const days = Array.from({ length: nights }, (_, i) => nights - i).find((count) => fits(rooms.slice(0, 1), count));
  return `${nights} nights are too many to save at once. Book ${rooms.length > 1 ? 'one room ' : ''}until ${dayText(addDays(arrival, days))} first, then make the stay longer on the bill.`;
}

/** Books rooms for a guest: one held night and one charge for every room and night, all saved together or not at all. */
export async function book(store, input, ctx) {
  const stay = stayFrom(input, ctx);
  const guest = await guestFor(store, input.customer, ctx);
  const rooms = await roomsFor(store, input.rooms);
  const over = tooBig(input);
  if (over) fail(over, 'departure');
  await mustBeFree(store, rooms.map((r) => r.room), stay.days);
  if (input.checkInNow) await readyToEnter(store, stay, rooms, ctx);

  const people = headCount(input);
  const booking = ctx.id();
  const facts = { ...(await sourceOf(store, input)), Customer: guest.id, GuestName: guest.name, Phone: guest.phone, Arrival: stay.arrival, Departure: stay.departure,
    Adults: people.adults, Children: people.children, EventName: input.eventName, Notes: input.notes };
  const { steps: nights, chosen } = await nightSteps(store, { rooms, days: stay.days, booking, discounts: discountsOf(input.discount ?? input.discounts, { people: people.all }) }, ctx);
  const steps = [...guest.steps, create('booking', booking, facts), ...nights];
  if (input.deposit && !isBlank(input.deposit.amount)) steps.push(await depositStep(store, { ...input.deposit, booking, customer: guest.id, seq: 1 }, ctx));
  const about = { id: booking, GuestName: guest.name };
  for (const wanted of rooms) steps.push(...await typedPrice(store, input, ctx, wanted, about));
  steps.push(...await agreedDiscount(store, input, ctx, about), ...await givenDiscounts(store, input, ctx, about, nights));
  if (input.checkInNow) {
    const entering = nights.filter((s) => s.contentType === 'roomNight' && s.data.Night === stay.arrival).map((s) => ({ ...s.data, id: s.id }));
    const { steps: keys, first } = await enterRooms(store, ctx, { booking, nights: entering });
    steps.push(...keys, changeState(ctx, { id: booking }, 'CheckIn', 'InHouse', { ActualIn: nowText(ctx), Staying: true, RoomTaken: first, IdShown: input.idShown }));
  }

  const total = await priceAll(store, nights);
  return command(ctx, steps, {
    id: booking, booking, customer: guest.id, nights: stay.days.length * rooms.length, total, choice: choiceOf(chosen),
    warnings: [...capacityWarnings(rooms, people.all), ...await otherBookings(store, guest)],
  }, 'This booking is too much to save at once. Save fewer rooms or nights first, then add the others on the bill.');
}

export const typedPrice = (store, input, ctx, { room, price, listed, typed }, booking) => lowerPrice(store, input, ctx, {
  typed: typed && price, listed, what: `Room ${room.Code}, a night`, booking, reason: input.reason,
});

/** Approval and note for a discount that is agreed by hand. Nothing for one by law or a promo. */
export async function agreedDiscount(store, input, ctx, booking) {
  const given = input.discount ?? input.discounts;
  const asked = manualIn(input, given);
  if (!asked) return [];
  const { percentOff, amountOff } = [given].flat().find((d) => d?.kind === 'Manual');
  const who = await approval(store, asked, ctx, 'A discount agreed by hand');
  const size = [!isBlank(percentOff) && `${percentOff} percent`, !isBlank(amountOff) && `PHP ${dec(amountOff).toFixed(2)} a charge`].filter(Boolean).join(' and ');
  return [note(ctx, { action: 'Discount agreed', ...billOf(booking), detail: `${size} off`, reason: input.reason }, who)];
}

const DISCOUNT_WORDS = { Senior: 'Senior', PWD: 'PWD', Athlete: 'Athlete', SoloParent: 'Solo parent', Promo: 'Promo' };

/** A note for each discount by law or promo that these steps give, with what it takes off. One agreed by hand has its own note. */
export async function givenDiscounts(store, input, ctx, booking, steps) {
  const lines = steps.filter((s) => s.op === 'create' && s.contentType === 'folioLine' && DISCOUNT_WORDS[s.data.DiscountKind] && dec(s.data.Qty).cmp(0) > 0);
  if (lines.length === 0) return [];
  const [priced, staff] = await Promise.all([Promise.all(lines.map((s) => store.preview('folioLine', s.data))), staffOf(store, ctx)]);
  return [...new Set(lines.map((s) => s.data.DiscountKind))].map((kind) => {
    const own = priced.filter((_, i) => lines[i].data.DiscountKind === kind);
    const off = ['LessVat', 'StatutoryDiscount', 'OtherDiscount'].reduce((all, field) => all.add(sumOf(own, field)), dec(0));
    return note(ctx, { action: 'Discount given', ...billOf(booking), detail: `${DISCOUNT_WORDS[kind]}, ${own.length} ${own.length === 1 ? 'charge' : 'charges'}: ${peso(off)} off`, reason: input.reason }, { staff });
  });
}

async function otherBookings(store, guest) {
  if (guest.steps.length > 0) return [];
  const all = await Promise.all((await customerIds(store, guest.id)).map((Customer) => listAll(store, 'booking', { where: { Customer } })));
  const open = all.flat().filter((b) => ['Reserved', 'InHouse'].includes(b.state));
  return open.length > 0 ? [`${guest.name} already has another booking: ${open.map((b) => b.Number || 'number follows').join(', ')}.`] : [];
}

function stayFrom(input, ctx) {
  const arrival = dayFrom(input.arrival, 'arrival', 'arrival');
  const departure = dayFrom(input.departure, 'departure', 'departure');
  if (departure <= arrival) fail('The guest must leave after the day they arrive.', 'departure');
  if (arrival < today(ctx)) fail(`${dayText(arrival)} is already over. Choose today or a later day.`, 'arrival');
  return { arrival, departure, days: nightsOf(arrival, departure) };
}

async function readyToEnter(store, stay, rooms, ctx) {
  if (stay.arrival > today(ctx) && stay.arrival > dayOf(ctx.now)) fail('Only a stay that starts today can be checked in now.', 'arrival');
  await mustBeReady(store, rooms.map((r) => r.room));
}

function headCount(input) {
  const adults = countFrom(input.adults, 'adults', 'The number of adults') ?? 1;
  const children = countFrom(input.children, 'children', 'The number of children') ?? 0;
  if (adults < 1) fail('At least one adult must stay.', 'adults');
  if (children < 0) fail('The number of children cannot be below zero.', 'children');
  return { adults, children, all: adults + children };
}

async function guestFor(store, input, ctx) {
  if (input?.id) {
    const found = await currentCustomer(store, input.id);
    return { id: found.id, name: nameOf(found), phone: found.Phone, steps: [] };
  }
  if (!String(input?.LastName ?? '').trim()) fail("Write the guest's last name.", 'customer');
  const id = ctx.id();
  const data = Object.fromEntries(CUSTOMER_FIELDS.filter((name) => !isBlank(input[name])).map((name) => [name, typeof input[name] === 'string' ? input[name].trim() : input[name]]));
  return { id, name: nameOf(data), phone: data.Phone, steps: [create('customer', id, data)] };
}

async function sourceOf(store, input) {
  const source = input.source || (input.agent ? 'Agent' : 'WalkIn');
  if (!SOURCES.includes(source)) fail('Choose where the booking came from.', 'source');
  if (source === 'Agent' && !input.agent) fail('Choose the agent.', 'agent');
  if (!input.agent) return { Source: source };
  const agent = await getOne(store, 'agent', input.agent, 'Choose the agent.', 'agent');
  return { Source: source, Agent: agent.id, AgentPercent: agent.Percent, AgentAmount: agent.Amount };
}

export async function roomsFor(store, input) {
  if (!Array.isArray(input) || input.length === 0) fail('Choose at least one room.', 'rooms');
  if (new Set(input.map((r) => r.room)).size !== input.length) fail('The same room is chosen twice.', 'rooms');
  return Promise.all(input.map(async (wanted) => {
    const room = await getRoom(store, wanted.room);
    const [rate, type] = await Promise.all([rateFor(store, room, wanted.rate), getOne(store, 'roomType', room.RoomType, `Room ${room.Code} has no room type.`, 'rooms')]);
    const extraBeds = countFrom(wanted.extraBeds, 'rooms', 'The number of extra beds') ?? 0;
    if (extraBeds < 0) fail('The number of extra beds cannot be below zero.', 'rooms');
    const extraBreakfasts = countFrom(wanted.extraBreakfasts, 'rooms', 'The number of extra breakfasts') ?? 0;
    mustHaveExtras(rate, extraBeds, extraBreakfasts, 'rooms');
    const listed = priceOn(rate, wanted.breakfast);
    const typed = amountFrom(wanted.price, 'rooms', 'The price');
    const price = typed ?? listed;
    if (price.cmp(0) < 0) fail('A price cannot be below zero.', 'rooms');
    return { room, rate, type, price, listed, typed: Boolean(typed), extraBeds, extraBreakfasts, breakfast: Boolean(wanted.breakfast) };
  }));
}

export function mustHaveExtras(rate, extraBeds, extraBreakfasts, field) {
  if (extraBreakfasts < 0) fail('The number of extra breakfasts cannot be below zero.', field);
  if (extraBreakfasts > extraBeds) fail('There cannot be more extra breakfasts than extra beds.', field);
  if (extraBeds > 0 && isBlank(rate.ExtraBed)) fail(`The price ${rate.Name} has no extra bed in it.`, field);
  if (extraBreakfasts > 0 && isBlank(rate.ExtraBreakfast)) fail(`The price ${rate.Name} has no extra breakfast in it.`, field);
}

export const extrasOf = (room, rate, beds, breakfasts) => [
  { Kind: 'ExtraBed', Description: `Extra bed, room ${room.Code}`, Qty: beds, UnitPrice: rate.ExtraBed },
  { Kind: 'ExtraBreakfast', Description: `Extra breakfast, room ${room.Code}`, Qty: breakfasts, UnitPrice: rate.ExtraBreakfast },
].filter((extra) => extra.Qty > 0);

export const roomLineText = (room, rateName, breakfast) => `Room ${room.Code}, ${rateName}${breakfast ? ', with breakfast' : ''}`;

/** The held nights and their charges. The name of an event stands on the nights of its hall. */
export async function nightSteps(store, { rooms, days, booking, discounts, eventName }, ctx) {
  const tax = await taxTable(store);
  const byLaw = discounts.filter((d) => isByLaw(d.kind));
  const steps = [];
  const chosen = [];
  for (const night of days) {
    for (const { room, rate, type, price, extraBeds, extraBreakfasts, breakfast } of rooms) {
      const held = ctx.id();
      steps.push(holdNight(ctx, held, { Room: room.id, Night: night, Booking: booking, Hold: 'Guest', Rate: rate.id, RateName: rate.Name, Breakfast: breakfast, Note: type.Use === 'Function' ? eventName : null }));
      const base = withRates({ Booking: booking, Room: room.id, RoomNight: held, Night: night, BusinessDate: night, Qty: 1 }, tax);
      const kind = type.Use === 'Function' ? 'Function' : 'Room';
      const line = { ...base, Kind: kind, Description: roomLineText(room, rate.Name, breakfast), UnitPrice: price.toNumber() };
      const pick = await chooseDiscount(store, line, discounts, tax.on(night));
      if (pick.amounts.length > 0 || pick.won) chosen.push(pick);
      steps.push(newLine(ctx, pick.line));
      for (const extra of extrasOf(room, rate, extraBeds, extraBreakfasts)) {
        steps.push(newLine(ctx, (await chooseDiscount(store, { ...base, ...extra }, byLaw, tax.on(night))).line));
      }
    }
  }
  return { steps, chosen };
}

export async function priceAll(store, steps) {
  const lines = steps.filter((s) => s.op === 'create' && s.contentType === 'folioLine');
  const priced = await Promise.all(lines.map((s) => store.preview('folioLine', s.data)));
  return stored(sumOf(priced, 'LineTotal'));
}

function capacityWarnings(rooms, people) {
  if (rooms.some((r) => isBlank(r.type.Capacity))) return [];
  const places = rooms.reduce((total, r) => total + Number(r.type.Capacity) + r.extraBeds, 0);
  return people > places ? [`${people} people are staying, but the rooms and extra beds have places for ${places}.`] : [];
}
