import {
  amountFrom, command, countFrom, create, dayFrom, dayOf, dayText, dec, fail, getOne, isBlank, nowText, stored, sumOf, today, transition,
} from './common.mjs';
import { choiceOf, chooseDiscount, discountsOf, isByLaw } from './discounts.mjs';
import { newLine, withRates } from './lines.mjs';
import { depositStep } from './payments.mjs';
import { MOST_NIGHTS, getRoom, mustBeFree, mustBeReady, nightsOf, priceOn, rateFor } from './rooms.mjs';
import { taxTable } from './tax.mjs';

const CUSTOMER_FIELDS = ['LastName', 'FirstName', 'Company', 'Phone', 'Email', 'Address', 'Nationality', 'BirthDate', 'IdKind', 'IdNumber', 'CreditLimit', 'Notes'];
const SOURCES = ['WalkIn', 'Phone', 'Online', 'Agent', 'Other'];

/** Books rooms for a guest: one held night and one charge for every room and night, all saved together or not at all. */
export async function book(store, input, ctx) {
  const stay = stayFrom(input, ctx);
  const guest = await guestFor(store, input.customer, ctx);
  const rooms = await roomsFor(store, input.rooms);
  if (stay.days.length * rooms.length > MOST_NIGHTS) {
    fail(`This is ${stay.days.length * rooms.length} room-nights. One booking can hold ${MOST_NIGHTS}. Split the stay into two bookings.`, 'departure');
  }
  await mustBeFree(store, rooms.map((r) => r.room), stay.days);
  if (input.checkInNow) await readyToEnter(store, stay, rooms, ctx);

  const people = headCount(input);
  const booking = ctx.id();
  const facts = { ...(await sourceOf(store, input)), Customer: guest.id, GuestName: guest.name, Phone: guest.phone, Arrival: stay.arrival, Departure: stay.departure,
    Adults: people.adults, Children: people.children, EventName: input.eventName, Notes: input.notes };
  const { steps: nights, chosen } = await nightSteps(store, { rooms, days: stay.days, booking, discounts: discountsOf(input.discount ?? input.discounts, { people: people.all }) }, ctx);
  const steps = [...guest.steps, create('booking', booking, facts), ...nights];
  if (input.deposit && !isBlank(input.deposit.amount)) steps.push(await depositStep(store, { ...input.deposit, booking, customer: guest.id, seq: 1 }, ctx));
  if (input.checkInNow) steps.push(transition(booking, 'CheckIn', { ActualIn: nowText(ctx), IdShown: input.idShown }));

  const total = await priceAll(store, nights);
  return command(ctx, steps, {
    id: booking, booking, customer: guest.id, nights: stay.days.length * rooms.length, total, choice: choiceOf(chosen), warnings: capacityWarnings(rooms, people.all),
  }, 'This booking is too long to save at once. Split the stay into two bookings.');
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
    let found = await getOne(store, 'customer', input.id, 'Choose the guest again.', 'customer');
    if (found.state === 'Merged' && found.MergedInto) found = await getOne(store, 'customer', found.MergedInto, 'Choose the guest again.', 'customer');
    return { id: found.id, name: nameOf(found), phone: found.Phone, steps: [] };
  }
  if (!String(input?.LastName ?? '').trim()) fail("Write the guest's last name.", 'customer');
  const id = ctx.id();
  const data = Object.fromEntries(CUSTOMER_FIELDS.filter((name) => !isBlank(input[name])).map((name) => [name, typeof input[name] === 'string' ? input[name].trim() : input[name]]));
  return { id, name: nameOf(data), phone: data.Phone, steps: [create('customer', id, data)] };
}

export const nameOf = (customer) => [customer.FirstName, customer.LastName].filter(Boolean).join(' ');

async function sourceOf(store, input) {
  const source = input.source || (input.agent ? 'Agent' : 'WalkIn');
  if (!SOURCES.includes(source)) fail('Choose where the booking came from.', 'source');
  if (source === 'Agent' && !input.agent) fail('Choose the agent.', 'agent');
  if (!input.agent) return { Source: source };
  const agent = await getOne(store, 'agent', input.agent, 'Choose the agent.', 'agent');
  return { Source: source, Agent: agent.id, AgentPercent: agent.Percent, AgentAmount: agent.Amount };
}

async function roomsFor(store, input) {
  if (!Array.isArray(input) || input.length === 0) fail('Choose at least one room.', 'rooms');
  if (new Set(input.map((r) => r.room)).size !== input.length) fail('The same room is chosen twice.', 'rooms');
  return Promise.all(input.map(async (wanted) => {
    const room = await getRoom(store, wanted.room);
    const [rate, type] = await Promise.all([rateFor(store, room, wanted.rate), getOne(store, 'roomType', room.RoomType, `Room ${room.Code} has no room type.`, 'rooms')]);
    const extraBeds = countFrom(wanted.extraBeds, 'rooms', 'The number of extra beds') ?? 0;
    if (extraBeds < 0) fail('The number of extra beds cannot be below zero.', 'rooms');
    if (extraBeds > 0 && isBlank(rate.ExtraBed)) fail(`The price ${rate.Name} has no extra bed in it.`, 'rooms');
    const price = amountFrom(wanted.price, 'rooms', 'The price') ?? priceOn(rate, wanted.breakfast);
    if (price.cmp(0) < 0) fail('A price cannot be below zero.', 'rooms');
    return { room, rate, type, price, extraBeds, breakfast: Boolean(wanted.breakfast) };
  }));
}

export const roomLineText = (room, rateName, breakfast) => `Room ${room.Code}, ${rateName}${breakfast ? ', with breakfast' : ''}`;

/** The held nights and their charges. */
async function nightSteps(store, { rooms, days, booking, discounts }, ctx) {
  const tax = await taxTable(store);
  const own = discounts.filter((d) => !isByLaw(d.kind));
  const steps = [];
  const chosen = [];
  for (const night of days) {
    for (const { room, rate, type, price, extraBeds, breakfast } of rooms) {
      const held = ctx.id();
      steps.push(create('roomNight', held, { Room: room.id, Night: night, Booking: booking, Hold: 'Guest', Rate: rate.id, RateName: rate.Name, Breakfast: breakfast }));
      const base = withRates({ Booking: booking, Room: room.id, RoomNight: held, Night: night, BusinessDate: night, Qty: 1 }, tax);
      const kind = type.Use === 'Function' ? 'Function' : 'Room';
      const line = { ...base, Kind: kind, Description: roomLineText(room, rate.Name, breakfast), UnitPrice: price.toNumber() };
      const pick = await chooseDiscount(store, line, discounts, tax.on(night));
      if (pick.amounts.length > 0 || pick.won) chosen.push(pick);
      steps.push(newLine(ctx, pick.line));
      if (extraBeds > 0) {
        const bed = { ...base, Kind: 'ExtraBed', Description: `Extra bed, room ${room.Code}`, Qty: extraBeds, UnitPrice: dec(rate.ExtraBed).toNumber() };
        const byLaw = discounts.filter((d) => !own.includes(d));
        steps.push(newLine(ctx, (await chooseDiscount(store, bed, byLaw, tax.on(night))).line));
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
