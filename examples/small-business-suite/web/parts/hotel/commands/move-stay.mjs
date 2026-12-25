// Other dates for a booking whose guest has not come yet. The nights given up and the nights taken are one batch, so nobody is without a room in between.
import {
  addDays, command, datedText, dayFrom, dayText, daysBetween, dec, fail, isBlank, loadFolio, mustBe, openDay, orZero, peso, sleptIn, stayOf, stored, sumOf, today,
} from './common.mjs';
import { billOf, changeText, note } from './approvals.mjs';
import { madeFrom, vatShare } from './deductions.mjs';
import { holdNight } from './history.mjs';
import { following, newLine, postingDay, replacement, strayCharges, undoLine, withRates } from './lines.mjs';
import { datedCharges, noGuests, planOf } from './move-plan.mjs';
import { MOST_NIGHTS, getRoom, mustBeFree, staffOf } from './rooms.mjs';
import { dropNights, owedWithout } from './stay.mjs';
import { taxTable } from './tax.mjs';

const TOO_MANY = 'These are too many nights to move in one step. Move one room at a time, or make the stay shorter first and longer again afterwards.';
const HERE = 'The guest is here already. Make the stay longer or shorter instead.';
const spanText = ({ arrival, departure }) => `${datedText(arrival)} to ${datedText(departure)}`;

/**
 * { booking, arrival, departure, room, rate, keepPrice, listPrice }. Without a departure the stay keeps its number of nights. With `room` only that room
 * moves. Everything of a night goes along by its number, see move-plan.mjs. An agreed price or discount is agreed again for the new dates.
 * result.rows says line by line what changes: { room, number, description, from, to, was, now, why }, with why one of moved, list, gone, new, day,
 * and posted, till, no day for a charge that stays where it is.
 */
export async function moveStay(store, input, ctx) {
  const folio = await loadFolio(store, input.booking);
  mustBe(folio.booking, ['Reserved'], folio.booking.state === 'InHouse' ? HERE : '');
  if (folio.nights.length === 0) fail('This booking holds no nights. Make a new booking.', 'arrival');
  const own = isBlank(input.room) ? folio.nights : folio.nights.filter((night) => night.Room === input.room);
  const rooms = new Map((await Promise.all([...new Set(own.map((night) => night.Room)), ...(isBlank(input.room) ? [] : [input.room])].map((id) => getRoom(store, id, 'room')))).map((room) => [room.id, room]));
  if (own.length === 0) fail(`Room ${rooms.get(input.room).Code} is not on this booking.`, 'room');
  const was = { ...stayOf({ booking: folio.booking, nights: own }), isHallOnly: sleptIn(own).some((night) => night.isDay) };
  const wanted = datesFrom(input, was, ctx);
  if (wanted.arrival === was.arrival && wanted.departure === was.departure) fail('The stay already has these dates.', 'arrival');

  const plan = await planOf(store, input, ctx, { folio, own, rooms, was, wanted });
  if (plan.dropped.length + plan.fresh.length === 0) fail('The stay already has these dates.', 'arrival');
  const nights = [...folio.nights.filter((night) => !plan.dropped.includes(night)), ...plan.fresh.map(({ to, night }) => ({ ...night, Night: to }))];
  mustHoldTogether(folio.nights, nights, rooms);
  const taken = new Set(own.map((night) => `${night.Room}|${night.Night}`));
  for (const room of rooms.values()) await mustBeFree(store, [room], plan.fresh.filter((one) => one.room === room && !taken.has(`${room.id}|${one.to}`)).map((one) => one.to), 'arrival');

  const now = stayOf({ booking: folio.booking, nights });
  const off = dropNights(folio, plan.dropped, ctx, 'Dates changed');
  const made = await freshNights(store, ctx, folio, plan);
  markMoved(off.steps, made.steps, now.arrival);
  const dated = await movedDays(store, ctx, datedCharges(folio, ctx, { own, after: nights, was, wanted }));
  const change = sumOf([...made.priced.values(), ...dated.priced.values()], 'LineTotal').sub(sumOf([...off.lines, ...dated.gone], 'LineTotal'));
  const balance = owedWithout(folio, []).balance.add(change);
  const about = isBlank(input.room) ? spanText(now) : `Room ${rooms.get(input.room).Code}: ${spanText(wanted)}`;
  const kept = note(ctx, { action: 'Dates changed', ...billOf(folio.booking), detail: `${about}, was ${spanText(was)}${changeText(change)}`, reason: input.reason }, { staff: await staffOf(store, ctx) });
  const left = [...folio.lines.filter((line) => !dated.gone.includes(line)), ...dated.steps.filter((step) => step.op === 'create').map((step) => ({ ...step.data, id: step.id }))];
  return command(ctx, [...off.steps, ...made.steps, ...dated.steps, kept], {
    id: folio.booking.id, booking: folio.booking.id, arrival: now.arrival, departure: now.departure, nights: daysBetween(now.arrival, now.departure),
    change: stored(change), balance: stored(balance), rows: [...nightRows(folio, plan, made.priced).sort(byRoom), ...dated.rows],
    warnings: [...warningsOf(balance, plan), ...dated.warnings, ...strayCharges(left, nights, ctx)],
  }, TOO_MANY);
}

const byRoom = (a, b) => String(a.room).localeCompare(String(b.room), 'en', { numeric: true });

function datesFrom(input, was, ctx) {
  const arrival = isBlank(input.arrival) ? was.arrival : dayFrom(input.arrival, 'arrival', 'arrival');
  const departure = isBlank(input.departure) ? addDays(arrival, Math.max(1, daysBetween(was.arrival, was.departure))) : dayFrom(input.departure, 'departure', 'departure');
  if (arrival < today(ctx)) fail(`${dayText(arrival)} is already over. Choose today or a later day.`, 'arrival');
  if (departure <= arrival) fail('The guest must leave after the day they arrive.', 'departure');
  if (daysBetween(arrival, departure) > Math.max(MOST_NIGHTS, daysBetween(was.arrival, was.departure))) fail(`A stay can be moved to at most ${MOST_NIGHTS} nights at a time.`, 'departure');
  return { arrival, departure };
}

/** The guests need a bed for every night between the first and the last, and a hall on a day they are here. */
function mustHoldTogether(before, after, rooms) {
  const open = openDay(after);
  if (open && !openDay(before)) fail(`Nobody would have a room on ${dayText(open)}. Move all rooms together, or choose dates that follow each other.`, 'arrival');
  const { arrival, departure } = stayOf({ booking: {}, nights: sleptIn(after) });
  const hall = after.find((night) => night.isDay && (night.Night < arrival || night.Night > departure));
  if (hall) fail(noGuests(rooms.get(hall.Room), hall.Night), 'room');
}

const priceOf = async (store, { id, data }) => ({ ...data, ...await store.preview('folioLine', Object.fromEntries(Object.entries(data).filter(([, value]) => !isBlank(value)))), id });

/** The nights taken, with their charges and the deductions that were made from those: { steps, priced: Map facts -> line, deducted: Map old -> line }. */
async function freshNights(store, ctx, folio, { fresh }) {
  const tax = await taxTable(store);
  const [steps, priced] = [[], new Map()];
  for (const { night, rate, to, room, charges } of fresh) {
    const held = ctx.id();
    steps.push(holdNight(ctx, held, { Room: room.id, Night: to, Booking: folio.booking.id, Hold: 'Guest', Rate: rate.id, RateName: rate.Name, RateFrom: night.Rate === rate.id ? night.id : null, Breakfast: night.Breakfast, Note: night.Note }));
    for (const facts of charges) {
      const step = newLine(ctx, withRates({ ...facts, Booking: folio.booking.id, RoomNight: held, Night: to, BusinessDate: postingDay(to, ctx) }, tax));
      const line = await priceOf(store, step);
      steps.push(step);
      priced.set(facts, line);
      for (const old of madeFrom(folio.lines, [{ id: facts.BasedOn }])) {
        const taken = { ...old, TakenFrom: line.id };
        const follows = replacement(old, ctx, { TakenFrom: line.id, ...vatShare({ lines: [line] }, taken, old) });
        steps.push(follows);
        priced.set(old, await priceOf(store, follows));
      }
    }
  }
  return { steps, priced };
}

const STAYS = {
  posted: ({ Description, BusinessDate }) => `${Description} of ${dayText(BusinessDate)} is in the books already and stays on that day.`,
  till: ({ Description, BusinessDate }) => `${Description} of ${dayText(BusinessDate)} was charged at the till and stays on that day.`,
  'no day': ({ Description, BusinessDate }) => `${Description} stays on ${dayText(BusinessDate)}, because its day is not part of the new dates. Void it, or charge it for another day.`,
};

/** What was ordered for a day of the stay, on its new day. */
async function movedDays(store, ctx, charges) {
  const tax = await taxTable(store);
  const moving = charges.filter(({ why }) => !why);
  const steps = moving.map(({ line, to }) => newLine(ctx, withRates({ ...following(line, ctx), Replaces: line.id, BusinessDate: to }, tax)));
  const lines = await Promise.all(steps.map((step) => priceOf(store, step)));
  const priced = new Map(moving.map(({ line }, i) => [line, lines[i]]));
  return {
    steps: [...moving.flatMap(({ line }) => undoLine(line, ctx, 'Dates changed')), ...steps], gone: moving.map(({ line }) => line), priced,
    rows: charges.map(({ line, to, why }) => rowOf(line.Description, { from: line.BusinessDate, to, was: line.LineTotal, now: (priced.get(line) ?? line).LineTotal, why: why || 'day' })),
    warnings: charges.filter(({ why }) => why).map(({ line, why }) => STAYS[why](line)),
  };
}

const rowOf = (description, { room = null, number = null, from, to, was, now, why }) => ({ room, number, description, from, to, was: was === null ? null : stored(was), now: now === null ? null : stored(now), why });

/** What each charge of a night was and is now. A night that is held as it was has the charges of the night it stands for. */
function nightRows(folio, { nights }, priced) {
  const known = new Map(folio.lines.map((line) => [line.id, line]));
  return nights.flatMap(({ room, number, from, to, charges }) => charges.flatMap((facts) => {
    const old = known.get(facts.BasedOn) ?? null;
    const place = { room: room.Code, number, from, to };
    const row = (line, made) => rowOf(line.Description, { ...place, was: line.LineTotal ?? null, now: to ? made?.LineTotal ?? line.LineTotal : null, why: !to ? 'gone' : !from ? 'new' : isOtherPrice(line, made) ? 'list' : 'moved' });
    return [row(old ?? facts, priced.get(facts)), ...(old ? madeFrom(folio.lines, [old]).map((line) => row(line, priced.get(line))) : [])];
  }));
}
const isOtherPrice = (line, made) => Boolean(made) && line.UnitPrice !== undefined && !dec(line.UnitPrice).eq(made.UnitPrice);

/** One night of the batch says where the stay went, because the dates on the booking itself are never written again. */
function markMoved(off, added, arrival) {
  const step = added.find((one) => one.contentType === 'roomNight') ?? off.find((one) => one.transition === 'Release');
  step.data = { ...step.data, MovedTo: arrival };
}

function warningsOf(balance, { nights }) {
  const more = nights.filter((one) => !one.from);
  const hadLess = more.length > 0 && nights.some((one) => one.from && one.charges.some((facts) => (facts.DiscountKind ?? 'None') !== 'None' || orZero(facts.UnitPrice).isZero()));
  return [
    balance.cmp(0) < 0 && `${peso(balance.neg())} was paid too much. Give it back, or keep it for later charges.`,
    hadLess && `${more.length === 1 ? 'The new night has' : 'The new nights have'} the usual price and no discount. Give the discount on the bill if it is for ${more.length === 1 ? 'that night' : 'those nights'} too.`,
  ].filter(Boolean);
}
