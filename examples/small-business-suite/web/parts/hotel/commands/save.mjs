// The last step of every command that changes a bill: it takes a turn on what it changes, puts the steps in the order the store can check them,
// and adds the approvals the store will ask for. What needs one is worked out here exactly as the rules in package/parts/hotel.json do.
import { approvalFor, isApproval } from '../../shared/approval.mjs';
import { STEP_LIMIT, ZERO, dayOf, dec, fail, isBlank, later, orZero, stored, sumOf } from './common.mjs';
import { accountOf, inTurn, turnsOf } from '../../shared/turns.mjs';
import { deductionsFollow } from './deductions.mjs';
import { linesOf, nightsOf } from './history.mjs';

const isNew = (step, type) => step.op === 'create' && step.contentType === type;
const isVoid = (step) => step.op === 'transition' && step.transition === 'Void';
const isRelease = (step) => step.op === 'transition' && step.transition === 'Release';
const above = (amount) => (amount.cmp(0) > 0 ? amount : ZERO);
const BY_THE_NIGHT = ['Room', 'Function', 'ExtraBed', 'ExtraBreakfast'];

const ENDS = ['CheckIn', 'CheckOut', 'Cancel', 'MarkNoShow', 'Reopen'];
const CHANGES = ['folioLine', 'roomNight', 'payment'];

/** Every command works from the bill as it read it. When somebody else changes the bill before this is saved, it has to look again. */
export const onBill = (command) => async (store, input, ctx) => {
  const bill = input.booking ?? (isBlank(input.payment) ? null : (await store.get(input.payment))?.data.Booking);
  const seen = isBlank(bill) ? new Map() : new Map([[bill, await turnsOf(store, bill)]]);
  const made = await command(store, input, ctx);
  const follow = await deductionsFollow(store, ctx, made.steps, String(input.reason ?? '').trim() || 'VAT of the bill changed');
  const planned = [...made.steps, ...follow.steps];
  const book = new Book(store, ctx, planned);
  const steps = inTurn(ctx, await changedBy(planned, book), await complete(store, input, ctx, book, planned), seen);
  if (steps.length > STEP_LIMIT) fail(made.tooMany);
  return { ...made, steps, result: withChange(made.result, follow.change) };
};

/** What a command worked out for the bill, with what the deductions that follow come to. */
const withChange = (result, more) => (more.isZero() ? result : { ...result, ...Object.fromEntries(['change', 'balance'].filter((name) => result?.[name] !== undefined).map((name) => [name, stored(more.add(result[name]))])) });

/** The bills these steps change, and the shift they put money in or take it out of. */
async function changedBy(steps, book) {
  const found = { bills: [], shifts: [] };
  await Promise.all(steps.map(async (step) => {
    if (step.transition === 'Close') found.shifts.push(step.id);
    else if (ENDS.includes(step.transition)) found.bills.push(step.id);
    else if (isVoid(step) || isRelease(step) || CHANGES.includes(step.contentType)) {
      const { Booking, Sale, Shift, MethodKind } = step.data?.Booking ? step.data : await (isRelease(step) ? book.night(step.id) : book.line(step.id));
      found.bills.push(Booking, Sale, isNew(step, 'payment') ? accountOf(step.data) : null);
      if (MethodKind) found.shifts.push(Shift);
    }
  }));
  return found;
}

async function complete(store, input, ctx, book, steps) {
  const [approvals, stamped] = await withApprovals(store, input, ctx, book, steps);
  return [...approvals, ...ORDER.flatMap((rank) => stamped.filter((s) => rankOf(s, ctx) === rank))];
}

/**
 * A charge is taken off only after its night was given up or the charge in its place is there, and after the deductions made from it are gone.
 * A new deduction is held against the bill as it is then.
 */
const ORDER = ['first', 'release', 'night', 'line', 'deduction gone', 'back', 'void', 'deduction', 'rest'];

function rankOf(step, ctx) {
  if (isApproval(step)) return 'first';
  if (isRelease(step)) return 'release';
  if (isVoid(step)) return linesOf(ctx).get(step.id)?.Kind === 'Deduction' ? 'deduction gone' : 'void';
  if (step.op !== 'create') return 'rest';
  if (['customer', 'booking'].includes(step.contentType)) return 'first';
  if (step.contentType === 'roomNight') return 'night';
  if (step.contentType !== 'folioLine') return 'rest';
  const isBack = dec(step.data.Qty).cmp(0) < 0;
  if (step.data.Kind === 'Deduction') return isBack ? 'deduction gone' : 'deduction';
  return isBack ? 'back' : 'line';
}

async function withApprovals(store, input, ctx, book, steps) {
  const needs = await Promise.all(steps.map((step) => book.needOf(step)));
  const bills = new Map();
  needs.filter(Boolean).forEach(({ bill, amount }) => bills.set(bill, (bills.get(bill) ?? ZERO).add(amount)));
  // A note that names someone else needs their approval too, also when no amount does.
  const named = steps.filter((s) => isNew(s, 'auditNote') && s.data.ApprovedBy && s.data.ApprovedBy !== s.data.Staff && !s.data.Approval);
  for (const { data } of named) if (!bills.has(data.SubjectId)) bills.set(data.SubjectId, ZERO);
  if (bills.size === 0) return [[], steps.map((step) => signed(step))];
  const { approver, approve } = await approvalFor(store, approverIn(input), ctx, 'Taking money off a bill');
  const why = String(input.reason ?? '').trim() || steps.find((s) => isNew(s, 'auditNote'))?.data.Action || 'Agreed at the desk';
  const given = new Map([...bills].map(([bill, amount]) => [bill, approve({ action: 'Bill', subject: bill, amount: stored(amount), reason: why })]));
  // The activity log says who agreed to it, also where the command could not know yet that somebody had to.
  const isOpen = (step) => isNew(step, 'auditNote') && !step.data.ApprovedBy && given.has(step.data.SubjectId);
  const sign = (step, i) => {
    if (named.includes(step)) return { ...step, data: { ...step.data, Approval: given.get(step.data.SubjectId).id } };
    if (isOpen(step)) return { ...step, data: { ...step.data, ApprovedBy: approver.id, Approval: given.get(step.data.SubjectId).id } };
    return signed(step, needs[i], given.get(needs[i]?.bill), approver);
  };
  return [[...given.values()], steps.map(sign)];
}

/** The approver of a discount agreed by hand can stand on the discount itself, where the form has it. */
const approverIn = (input) => ({ approvedBy: input.approvedBy || [input.discount ?? input.discounts ?? input.change?.discount].flat().find((d) => d?.approvedBy)?.approvedBy });

/** The name on a charge is that of the approval, or the one already on the charge it follows. */
function signed(step, need, approval, approver) {
  if (need) return { ...step, data: { ...step.data, [need.field]: approval.id, ...need.with, ...(isNew(step, 'folioLine') && { ApprovedBy: approver.id }) } };
  if (!isNew(step, 'folioLine') || step.data.ApprovedBy === undefined) return step;
  const { ApprovedBy, ...data } = step.data;
  return { ...step, data };
}

/** What a command read and wrote, and what each step takes off. */
class Book {
  #store;
  #ctx;
  #steps;
  #read = new Map();

  constructor(store, ctx, steps) {
    Object.assign(this, { made: new Map(steps.filter((s) => s.op === 'create').map((s) => [s.id, s.data])) });
    this.#store = store;
    this.#ctx = ctx;
    this.#steps = steps;
  }

  /** An entry that was stored before this command, or null. */
  get(id) {
    if (isBlank(id) || this.made.has(id)) return Promise.resolve(null);
    if (!this.#read.has(id)) this.#read.set(id, this.#store.get(id));
    return this.#read.get(id);
  }

  async data(id) {
    return this.made.get(id) ?? (await this.get(id))?.data ?? {};
  }

  line = async (id) => linesOf(this.#ctx).get(id) ?? this.data(id);
  night = async (id) => nightsOf(this.#ctx).get(id) ?? this.data(id);

  /** { bill, amount, field, with } where the store asks for an approval, or null. */
  async needOf(step) {
    if (isNew(step, 'folioLine')) {
      const amount = dec(step.data.Qty).cmp(0) < 0 ? await this.#takenOff(step.data.TakesBack) : await this.#belowList(step.data);
      return amount.isZero() ? null : { bill: step.data.Booking, amount, field: 'Approval', with: { TakenOff: stored(amount) } };
    }
    if (isNew(step, 'roomNight')) return await this.#hasOwnPrice(step.data) ? null : { bill: step.data.Booking, amount: ZERO, field: 'Approval' };
    if (isRelease(step)) return this.#sleptIn(step);
    if (!isVoid(step) || !linesOf(this.#ctx).has(step.id)) return null;
    const amount = await this.#takenOff(step.id);
    return amount.isZero() ? null : { bill: (await this.line(step.id)).Booking, amount, field: 'VoidApproval', with: { VoidTakenOff: stored(amount) } };
  }

  /** Nothing when the night was given up before it was used, else what the charges in its place do not make good. */
  async #takenOff(id) {
    const line = await this.line(id);
    if (BY_THE_NIGHT.includes(line.Kind) && !isBlank(line.RoomNight) && await this.#neverUsed(line)) return ZERO;
    const again = [...this.made.values()].filter((data) => data.Replaces === id);
    return above(again.reduce((left, data) => left.sub(dec(data.Qty).mul(data.UnitPrice).round(2)), orZero(line.Gross)));
  }

  /** Once the guest has checked in, tonight counts as used: only a night that is still to come costs nothing to give up. */
  async #neverUsed({ RoomNight, Booking }) {
    const night = await this.night(RoomNight);
    if (night.Booking !== Booking) return false;
    if (!this.#steps.some((s) => isRelease(s) && s.id === RoomNight)) return night.Unused === 'yes';
    return isBlank((await this.get(Booking))?.data.ActualIn) || night.Night > this.#clockDay();
  }

  #clockDay = () => (this.#store.can('create', 'approval') ? later(dayOf(this.#ctx.now), dayOf(new Date())) : dayOf(this.#ctx.now));

  async #belowList(line) {
    const old = await this.#follows(line);
    const [qty, price] = [dec(line.Qty), dec(line.UnitPrice)];
    const listed = await this.#floor(line, orZero(await this.#listPrice(line, price)));
    const gross = above(qty.mul(price).round(2));
    const setting = await this.data(line.TaxSetting);
    const byLaw = { PWD: setting.PwdRate, Senior: setting.SeniorRate, Athlete: setting.SeniorRate, SoloParent: setting.SeniorRate }[line.DiscountKind];
    const beyond = (value, most) => above(orZero(value).sub(orZero(most)));
    const vatOff = line.RemovesVat && !['Senior', 'PWD'].includes(line.DiscountKind) ? orZero(line.VatRate) : ZERO;
    const shareBeyond = (one) => beyond(line.PercentOff, one?.PercentOff).div(100).add(beyond(line.DiscountRate, orZero(byLaw).max(orZero(one?.DiscountRate)))).add(vatOff);
    // What was agreed counts for as many as it was agreed for. The rest is new.
    const kept = old ? qty.min(old.Qty) : ZERO;
    const more = qty.sub(kept);
    const share = kept.mul(shareBeyond(old)).add(more.mul(shareBeyond(null))).div(qty);
    const noNight = !old && isBlank(line.RoomNight) && ['Room', 'Function'].includes(line.Kind) ? gross.max(1) : ZERO;
    const low = above(listed.min(old?.UnitPrice ?? listed).sub(price)).mul(kept).add(above(listed.sub(price)).mul(more));
    return low.add(gross.mul(share).add(beyond(line.AmountOff, old?.AmountOff)).min(gross)).add(noNight).round(2);
  }

  /** A guest who stays longer keeps the price of the list they came in on, when the list went up since. A price that somebody agreed to is not carried on like that. */
  async #floor(line, listed) {
    const old = isBlank(line.BasedOn) || isBlank(line.RoomNight) ? null : await this.line(line.BasedOn);
    if (old?.AtList !== 'yes' || old.Booking !== line.Booking || old.Kind !== line.Kind) return listed;
    const [now, then] = await Promise.all([this.night(line.RoomNight), this.night(old.RoomNight)]);
    return now.Rate && now.Rate === then.Rate && now.Breakfast === then.Breakfast ? listed.min(old.UnitPrice) : listed;
  }

  /** The charge of the same thing on the same bill whose price and discount this one keeps. What was agreed once is only kept by the line in its place. */
  async #follows(line) {
    if (isBlank(line.BasedOn) || line.Replaces !== line.BasedOn) return null;
    const old = await this.line(line.BasedOn);
    return ['Booking', 'Kind', 'Item', 'Package'].every((name) => (old[name] ?? '') === (line[name] ?? '')) ? old : null;
  }

  async #listPrice(line, price) {
    if (line.Kind === 'Item') return (await this.data(line.Item)).Price;
    if (line.Kind === 'Package') {
      const { Price, ExtraGuestPrice } = await this.data(line.Package);
      return !isBlank(ExtraGuestPrice) && price.eq(ExtraGuestPrice) && await this.#isForMoreGuests(line) ? ExtraGuestPrice : Price;
    }
    const night = await this.night(line.RoomNight);
    const rate = await this.data(night.Rate);
    if (['Room', 'Function'].includes(line.Kind)) return night.Breakfast ? rate.WithBreakfast : rate.RoomOnly;
    return ['ExtraBed', 'ExtraBreakfast'].includes(line.Kind) ? rate[line.Kind] : 0;
  }

  /** The price of one more guest goes with a package that is on the bill, or with the line for more guests that it follows. */
  async #isForMoreGuests(line) {
    const old = isBlank(line.Replaces) ? null : await this.line(line.Replaces);
    if (old && old.Package === line.Package && dec(old.UnitPrice).eq(line.UnitPrice)) return true;
    const own = [...this.made.values()];
    const isSame = (one) => one.Kind === 'Package' && one.Package === line.Package && one.Booking === line.Booking;
    if (own.slice(0, own.indexOf(line)).some(isSame)) return true;
    const found = await this.#store.list('folioLine', { where: { Booking: line.Booking, Kind: 'Package', Package: line.Package }, state: 'Posted' });
    return sumOf(found, (one) => one.data.Qty).cmp(0) > 0;
  }

  /** A price belongs to one type of room. After a move it is kept only within that type. */
  async #hasOwnPrice(night) {
    if (night.Hold !== 'Guest') return true;
    const typeOf = async (room) => (await this.data(room)).RoomType;
    const [type, rate, from] = await Promise.all([typeOf(night.Room), this.data(night.Rate), night.RateFrom ? this.night(night.RateFrom) : null]);
    return rate.RoomType === type || Boolean(from && from.Rate === night.Rate && from.Booking === night.Booking && await typeOf(from.Room) === type);
  }

  /** The server looks at its own clock, so someone who may approve does so also where only the real day is later. */
  async #sleptIn({ id }) {
    const night = await this.night(id);
    if (isBlank(night.Booking) || !['InHouse', 'CheckedOut'].includes((await this.get(night.Booking))?.state)) return null;
    const now = this.#store.can('create', 'approval') ? Math.max(new Date(this.#ctx.now), Date.now()) : new Date(this.#ctx.now).getTime();
    return Date.parse(night.Night) < now - 22 * 3600000 ? { bill: night.Booking, amount: ZERO, field: 'ReleaseApproval' } : null;
  }
}
