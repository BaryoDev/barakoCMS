// A small shop in memory, made for one comparison and worked with the same commands and reports the screens use.
import { dec } from '../../engine/decimal.mjs';
import { LocalStore } from '../../engine/local-store.mjs';
import { run } from '../../engine/run.mjs';
import { packageDocument, selfTransitions } from '../../package/suite.mjs';
import { create } from '../../parts/inventory/commands/common.mjs';
import * as stock from '../../parts/inventory/commands.mjs';
import { purchaseOrders, stockCard } from '../../parts/inventory/reports.mjs';
import * as till from '../../parts/pos/commands.mjs';
import { shiftReport } from '../../parts/pos/reports.mjs';

const OWNER = { id: '30000000-0000-4000-8000-000000000001', name: 'Sample owner', roles: ['Owner'] };
/** Voiding a sale takes a second person. */
const SECOND = { ...OWNER, id: '30000000-0000-4000-8000-000000000002', name: 'Sample supervisor' };
const DAY = '2026-03-05';
/** The highest limit there is. Without a limit the owner has to approve every sale on account. */
const CREDIT_LIMIT = 10_000_000;
const MEANS = { cash: 'Cash', credit_card: 'Card', credit: 'OnCredit' };

export const number = (value) => dec(value).toNumber();
/** The price list takes whole centavos. */
export const listPrice = (value) => (dec(value).eq(dec(value).round(2)) ? number(value) : undefined);
export const payTypeOf = (means) => Object.keys(MEANS).find((type) => MEANS[type] === means);

/** What the suite refuses has no figures. Any other failure is a fault here and is passed on. */
export async function attempt(work) {
  try {
    return await work();
  } catch (error) {
    if (error.name === 'CommandError' || (error.name === 'StoreError' && error.status < 500)) return null;
    throw error;
  }
}

export class Shop {
  #count = 0;
  #till = OWNER;

  static async open({ day = DAY, vatRate = '0.12', seniorRate = '0.20' } = {}) {
    const shop = new Shop();
    shop.store = new LocalStore(packageDocument, { user: OWNER, selfTransitions, timeZone: 'Asia/Manila', clock: () => shop.now });
    shop.at(day);
    shop.staff = new Map();
    shop.shifts = new Map();
    shop.staff.set(OWNER.name, { id: await shop.add('staff', { Name: OWNER.name, Position: 'Owner', UserId: OWNER.id }), user: OWNER });
    shop.second = await shop.add('staff', { Name: SECOND.name, Position: 'Supervisor', UserId: SECOND.id });
    shop.place = await shop.add('location', { Name: 'Store', Kind: 'Store' });
    shop.supplier = await shop.add('supplier', { Name: 'Sample supplier' });
    await shop.add('taxSetting', {
      EffectiveFrom: '2000-01-01', VatRegistered: !dec(vatRate).isZero(), VatRate: number(vatRate), PricesIncludeVat: true, SeniorRate: number(seniorRate), PwdRate: number(seniorRate), ServiceRate: 0, RoomShare: 'OwnShare',
    });
    await shop.add('stockSetting', { BelowZero: 'Warn', Location: shop.place });
    await shop.add('shopSetting', { Location: shop.place, OverCredit: 'Approve', CreditDays: 15 });
    for (const kind of Object.values(MEANS)) await shop.add('payMethod', { Name: kind, Kind: kind });
    return shop;
  }

  at(day, time = '09:00') {
    this.day = day;
    this.now = new Date(`${day}T${time}:00+08:00`);
  }

  async add(type, data) {
    const step = create(type, crypto.randomUUID(), data);
    await this.store.batch([step]);
    return step.id;
  }

  async do(command, input, user = OWNER) {
    this.store.user = user;
    const ctx = { now: this.now, businessDate: this.day, user, shift: this.shift, settings: {}, id: () => crypto.randomUUID() };
    try {
      return (await run(this.store, command, input, ctx)).result;
    } finally {
      this.store.user = OWNER;
    }
  }

  async addItem({ name, cost, price, vatable = true, senior = false, tracked = false, reorderLevel }) {
    this.#count += 1;
    return (await this.do(stock.addItem, {
      code: `ITEM-${this.#count}`, name, unit: 'piece', cost: cost && number(cost), price: price && number(price), vat: vatable ? 'Vatable' : 'Exempt', discountEligible: senior, trackStock: tracked, reorderLevel,
    })).id;
  }

  /** Counted at what the drawer should hold, so nothing is over or short. */
  async #closeShift(row, user) {
    const { expectedCash } = await shiftReport(this.store, { shift: row.shift });
    await this.do(till.closeShift, { shift: row.shift, counted: { cash: expectedCash } }, user);
    row.isClosed = true;
  }

  /** The shift of this cashier on the day the shop is at. Each works in a shift opened with their own sign-in, and closes the one before it first. */
  async openShift(cashier = OWNER.name) {
    const key = `${this.day}|${cashier}`;
    if (!this.staff.has(cashier)) {
      const user = { ...OWNER, id: crypto.randomUUID(), name: cashier };
      this.staff.set(cashier, { id: await this.add('staff', { Name: cashier, Position: 'Cashier', UserId: user.id }), user });
    }
    const { id, user } = this.staff.get(cashier);
    this.#till = user;
    if (!this.shifts.has(key)) {
      for (const row of this.shifts.values()) if (row.cashier === cashier && !row.isClosed) await this.#closeShift(row, user);
      const { shift } = await this.do(till.openShift, { drawer: key, cashier: id, openingCash: 0 }, user);
      this.shifts.set(key, { shift, day: this.day, cashier });
    }
    this.shift = this.shifts.get(key).shift;
  }

  async customer(data = {}) {
    return this.add('customer', { LastName: 'Sample', CreditLimit: CREDIT_LIMIT, ...data });
  }

  sell(lines, { payType = 'cash', customer, ...more } = {}) {
    return this.do(till.sell, { lines, customer, payments: [{ method: MEANS[payType] ?? MEANS.cash }], ...more }, this.#till);
  }

  /** On account while the owner is at the till, who also agrees to what goes over the limit. */
  sellOnAccount(lines, customer) {
    return this.sell(lines, { payType: 'credit', customer, approvedBy: this.staff.get(OWNER.name).id });
  }

  voidSale(sale) {
    return this.do(till.voidSale, { sale, reason: 'Sample', voidedBy: this.second }, SECOND);
  }

  order(lines, supplier = this.supplier) {
    return this.do(stock.createOrder, { supplier, location: this.place, lines, approvedBy: this.staff.get(OWNER.name).id });
  }

  /** Goods without a cost are marked as free, which says nothing about goods that have one. */
  receive(lines, more = {}) {
    return this.do(stock.receiveDelivery, { supplier: this.supplier, location: this.place, lines: lines.map((line) => ({ ...line, free: true })), ...more });
  }

  /** A delivery goes to the orders still waiting for this item, oldest first. What no order asked for is received by itself. */
  async receiveAgainstOrders(item, quantity) {
    let left = dec(quantity);
    const waiting = left.cmp(0) > 0 ? (await purchaseOrders(this.store)).rows.reverse() : [];
    for (const order of waiting) {
      for (const line of order.lines) {
        if (line.Item !== item || line.left === 0 || left.isZero()) continue;
        const qty = left.min(line.left);
        await this.receive([{ orderLine: line.id, qty: qty.toNumber() }], { order: order.id });
        left = left.sub(qty);
      }
    }
    if (!left.isZero() || waiting.length === 0) await this.receive([{ item, qty: left.toNumber() }]);
  }

  /** What a pack holds: { item, holds, factor }. */
  async addPack(pack) {
    return (await this.do(stock.addPack, pack)).id;
  }

  /** The price that a cost and a mark-up give, saved on the item: { price } as shown and { saved } as kept. */
  async priceFromMarkup(item, markup) {
    const { price, update } = await this.do(stock.setPrice, { item, markup });
    await this.store.update(update.id, update.data);
    return { price, saved: (await this.store.get(item)).data.Price };
  }

  /** A count sheet with one item, posted at once. */
  async countAs(item, quantity) {
    const { id } = await this.do(stock.recordCount, { location: this.place, lines: [{ item, counted: quantity }] });
    await this.do(stock.postCount, { count: id });
  }

  /** Stock to begin with. Below zero it is sold before it came in. */
  async setStock(item, quantity) {
    await (dec(quantity).cmp(0) < 0 ? this.sell([{ item, qty: dec(quantity).neg().toNumber() }]) : this.countAs(item, quantity));
  }

  /** What the stock card of an item ends with: { qty, value }. */
  async inStock(item) {
    return (await stockCard(this.store, { item, location: this.place })).closing;
  }
}
