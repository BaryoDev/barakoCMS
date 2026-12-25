// The shop's own record: what a careful owner would write in a notebook, worked out here a second time and never by the suite.
import { monthOf, nextPart, partOf, plus, share, sum } from './numbers.mjs';

export const BOOKS = {
  cash: '1010', cheque: '1020', card: '1030', eWallet: '1040', bank: '1050', receivable: '1120', goods: '1210', inputVat: '1310', payable: '2010', deposits: '2110', outputVat: '2210',
  capital: '3010', retained: '3030', sales: '4110', returns: '4120', lawDiscount: '4910', ownDiscount: '4920', soldGoods: '5010', stockLoss: '5020', supplies: '6050', bankCharges: '6090', overShort: '6910',
};
const HELD_IN = { Cash: BOOKS.cash, Cheque: BOOKS.cheque, Card: BOOKS.card, EWallet: BOOKS.eWallet, BankTransfer: BOOKS.bank };
export const BY_LAW = new Set(['Senior', 'PWD', 'Athlete']);
export const PAID_BACK = new Set(['Refund', 'DepositReturn']);
export const isMoney = (pay) => pay.means !== 'OnCredit';
export const signed = (pay) => (PAID_BACK.has(pay.kind) ? 0 - pay.amount : pay.amount);

/** What one line of goods comes to. Prices include VAT. `law` is Full for goods sold without VAT and a fifth off, Basic for the small discount on basic goods. */
export function priced({ qty, price, vatRate, percent = 0, off = 0, law = null, lawRate = 0, isTaxFree = false }) {
  const gross = partOf(qty, price, 1000);
  if (law === 'Full') {
    const [over, base] = [10000 - lawRate, isTaxFree ? 10000 + vatRate : 10000];
    const due = partOf(gross, over, base);
    const lessVat = isTaxFree ? gross - partOf(gross, 10000, base) : 0;
    const exempt = isTaxFree ? due : 0;
    return { gross, lessVat, discount: gross - lessVat - due, exempt, vat: partOf(due - exempt, vatRate, 10000 + vatRate), total: due };
  }
  const due = Math.max(0, partOf(gross, 10000 - percent, 10000) - off);
  return { gross, lessVat: 0, discount: gross - due, exempt: 0, vat: partOf(due, vatRate, 10000 + vatRate), total: due };
}

const addTo = (sums, account, amount) => { sums[account] = (sums[account] ?? 0) + amount; };
/** Accounts that are kept by person are booked as `account|who`. */
const accountOf = (key) => key.split('|')[0];
const push = (map, key, value) => { if (map.has(key)) map.get(key).push(value); else map.set(key, [value]); };

export class Record {
  constructor() {
    Object.assign(this, {
      taxes: [], items: new Map(), levels: new Map(), moves: [], slips: new Map(), slipsOn: new Map(), paysOn: new Map(), customers: new Map(), onAccount: new Map(), open: new Set(), weekly: new Map(),
      suppliers: new Map(), orders: new Map(), receipts: new Map(), bills: new Map(), supplierPays: new Map(), shifts: new Map(), shiftsOn: new Map(),
      wanted: new Map(), posted: new Map(), ledger: new Map(), papers: [], counts: {}, entries: [], persons: [], closings: [], closed: new Set(), notes: new Map(),
    });
  }

  tax(day) {
    return this.taxes.filter((tax) => tax.from <= day).at(-1);
  }

  // --- Goods

  level(item, place) {
    const key = `${item}|${place}`;
    if (!this.levels.has(key)) this.levels.set(key, { key, item, place, qty: 0, value: 0, average: this.items.get(item).cost });
    return this.levels.get(key);
  }

  /** Goods leave at what they are worth on average, and the last of them take all that is left. */
  leave(item, place, qty, move) {
    const level = this.level(item, place);
    const worth = this.worthOf(level, qty);
    level.qty -= qty;
    level.value -= worth;
    if (level.qty > 0) level.average = partOf(level.value, 100000, level.qty);
    this.moves.push({ ...move, level: level.key, item, place, qty: 0 - qty, value: 0 - worth, fix: 0, after: level.qty, valueAfter: level.value });
    return worth;
  }

  worthOf(level, qty) {
    if (level.qty <= 0) return partOf(qty, level.average, 100000);
    if (qty < level.qty) return partOf(level.value, qty, level.qty);
    return level.value + partOf(qty - level.qty, level.average, 100000);
  }

  /** Goods that were sold before they came get their true cost now: that is the fix. */
  come(item, place, qty, value, move) {
    const level = this.level(item, place);
    const [before, left] = [level.qty, level.qty + qty];
    const should = before >= 0 ? level.value + value : left > 0 ? partOf(value, left, qty) : partOf(level.value, left, before);
    const fix = should - level.value - value;
    level.qty = left;
    level.value = should;
    if (left > 0) level.average = partOf(should, 100000, left);
    else if (qty > 0) level.average = partOf(value, 100000, qty);
    this.moves.push({ ...move, level: level.key, item, place, qty, value: value + fix, fix, after: left, valueAfter: should });
    return value + fix;
  }

  onHand(item, place) {
    return this.levels.get(`${item}|${place}`)?.qty ?? 0;
  }

  /** Every level at the end of a day, from its movements: Map of its key to { qty, value }. */
  stockAt(day) {
    const held = new Map([...this.levels.keys()].map((key) => [key, { qty: 0, value: 0 }]));
    for (const move of this.moves) {
      if (move.date > day) continue;
      const one = held.get(move.level);
      one.qty += move.qty;
      one.value += move.value;
    }
    return held;
  }

  /** What layaways hold of each item in a place. */
  putAside(place, except) {
    const held = new Map();
    for (const id of this.open) {
      const slip = this.slips.get(id);
      if (slip.kind !== 'Layaway' || slip.id === except || slip.place !== place) continue;
      for (const line of slip.basket) if (this.items.get(line.item).tracked) held.set(line.item, (held.get(line.item) ?? 0) + line.qty * line.factor);
    }
    return held;
  }

  // --- Books

  /** What the books say of one person on one account at the end of a day. */
  personAt(account, who, day) {
    return sum(this.persons.filter(([date, key]) => date <= day && key === `${account}|${who}`), ([, , amount]) => amount);
  }

  book(day, part, account, amount) {
    if (!this.wanted.has(day)) this.wanted.set(day, { Till: {}, Stock: {} });
    addTo(this.wanted.get(day)[part], account, amount);
  }

  /** One entry in the books. */
  enter(day, amounts, debits = sum(Object.values(amounts).filter((amount) => amount > 0))) {
    if (Object.keys(amounts).length > 0) this.entries.push([day, debits]);
    if (!this.ledger.has(day)) this.ledger.set(day, {});
    for (const [account, amount] of Object.entries(amounts)) addTo(this.ledger.get(day), accountOf(account), amount);
    for (const [key, amount] of Object.entries(amounts)) if (key.includes('|')) this.persons.push([day, key, amount]);
  }

  /** What the day says now less what is in the books already. */
  unposted(day, part) {
    const [wanted, before] = [this.wanted.get(day)?.[part] ?? {}, this.posted.get(`${part} ${day}`) ?? {}];
    return Object.fromEntries([...new Set([...Object.keys(wanted), ...Object.keys(before)])].map((account) => [account, (wanted[account] ?? 0) - (before[account] ?? 0)]).filter(([, amount]) => amount !== 0));
  }

  /** Posting brings the books to what the day says now. True when there was something to post. */
  post(day, part) {
    const rest = this.unposted(day, part);
    this.posted.set(`${part} ${day}`, { ...this.wanted.get(day)?.[part] });
    this.enter(day, rest);
    return Object.keys(rest).length > 0;
  }

  isPosted(day, part) {
    return Object.keys(this.unposted(day, part)).length === 0;
  }

  balances({ from = '0000-01-01', to = '9999-12-31' } = {}) {
    const sums = {};
    for (const [day, amounts] of this.ledger) if (day >= from && day <= to) for (const [account, amount] of Object.entries(amounts)) addTo(sums, account, amount);
    return Object.fromEntries(Object.entries(sums).filter(([, amount]) => amount !== 0).sort());
  }

  // --- Sales

  addSlip(slip) {
    this.slips.set(slip.id, slip);
    push(this.slipsOn, slip.date, slip.id);
  }

  addPay(slip, pay) {
    slip.pays.push(pay);
    push(this.paysOn, pay.date, { slip: slip.id, pay });
    this.shifts.get(pay.shift).pays.push({ slip: slip.id, pay });
    this.#bookPay(slip, pay, 1);
    if (pay.means === 'OnCredit' && pay.kind === 'OnAccount') {
      slip.account = [{ date: pay.date, amount: pay.amount, id: pay.id }];
      push(this.onAccount, slip.customer, slip.id);
    }
  }

  #bookPay(slip, pay, sign) {
    const amount = signed(pay) * sign;
    const by = (account) => `${account}|${slip.customer ?? ''}`;
    this.book(pay.date, 'Till', pay.means === 'OnCredit' ? by(BOOKS.receivable) : HELD_IN[pay.means], amount);
    if (pay.kind === 'Deposit' || pay.kind === 'DepositReturn') this.book(pay.date, 'Till', by(BOOKS.deposits), 0 - amount);
    else if (pay.isLater) this.book(pay.date, 'Till', by(BOOKS.receivable), 0 - amount);
  }

  #bookLine(slip, line, sign = 1) {
    const { total, vat, discount } = line.amounts;
    const net = share(discount * 10000, 10000 + (line.isTaxFree ? 0 : line.vatRate));
    this.book(slip.date, 'Till', slip.kind === 'Return' ? BOOKS.returns : BOOKS.sales, (0 - (total - vat + net)) * sign);
    this.book(slip.date, 'Till', BY_LAW.has(line.discountKind) ? BOOKS.lawDiscount : BOOKS.ownDiscount, net * sign);
    this.book(slip.date, 'Till', BOOKS.outputVat, (0 - vat) * sign);
  }

  #bookGoods(day, part, change, against) {
    this.book(day, part, BOOKS.goods, change);
    this.book(day, part, against, 0 - change);
  }

  /** The goods of a sale leave the shelf one line after the other, and the sale is finished on its day. */
  finish(slip) {
    for (const line of slip.lines) {
      const item = this.items.get(line.item);
      line.unitCost = item.cost;
      if (item.tracked) {
        line.stock = this.leave(line.item, slip.place, line.qty * line.factor, { date: slip.date, kind: 'Sale' });
        this.#bookGoods(slip.date, 'Till', 0 - line.stock, BOOKS.soldGoods);
        line.cost = line.stock;
      } else line.cost = partOf(line.qty * line.factor, item.cost, 100000);
      this.#bookLine(slip, line);
    }
    slip.total = sum(slip.lines, (line) => line.amounts.total);
    for (const pay of slip.pays) if (pay.kind === 'Deposit') this.book(slip.date, 'Till', `${BOOKS.deposits}|${slip.customer}`, pay.amount);
    this.open.delete(slip.id);
    if (slip.use) this.use(slip.use, 1);
  }

  use({ id, week, amount }, sign) {
    this.weekly.set(`${id}|${week}`, (this.weekly.get(`${id}|${week}`) ?? 0) + amount * sign);
  }

  /** Goods of a sale come back. lines: [{ line, qty, isDamaged }]. Gives what they come to and what is taken off the account. */
  giveBack(slip, id, { date, shift, cashier, clock, lines, refunds, reason }) {
    const back = { id, kind: 'Return', of: slip.id, date, shift, cashier, clock, customer: slip.customer, state: 'Completed', place: slip.place, reason, lines: [], pays: [] };
    let covered = 0;
    for (const { line, qty, isDamaged } of lines) {
      const part = (amount) => nextPart(amount, line.qty, line.back, qty);
      const { total, vat, exempt, discount } = line.amounts;
      const made = {
        item: line.item, of: line.id, unit: line.unit, unitName: line.unitName, paidEach: partOf(part(total), 100000, qty), factor: line.factor, qty: 0 - qty, vatRate: line.isTaxFree ? 0 : line.vatRate, discountKind: line.discountKind, discountId: line.discountId, back: 0, covered: 0 - part(line.covered ?? 0),
        amounts: { gross: 0 - part(total), lessVat: 0, total: 0 - part(total), vat: 0 - part(vat), exempt: 0 - part(exempt), discount: 0 - part(discount) }, isDamaged,
      };
      const item = this.items.get(line.item);
      if (item.tracked && !isDamaged) {
        const value = this.come(line.item, slip.place, qty * line.factor, part(line.stock), { date, kind: 'SaleReturn' });
        this.#bookGoods(date, 'Till', value, BOOKS.soldGoods);
        made.cost = 0 - part(line.stock);
      } else made.cost = item.tracked || isDamaged ? 0 : 0 - partOf(qty * line.factor, line.unitCost, 100000);
      covered += part(line.covered ?? 0);
      line.back += qty;
      back.lines.push(made);
      this.#bookLine(back, made);
    }
    back.total = sum(back.lines, (line) => line.amounts.total);
    if (covered > 0) this.use({ ...slip.use, amount: covered }, -1);
    this.#payBack(slip, back, refunds);
    if (slip.lines.every((line) => line.back === line.qty)) slip.state = 'Returned';
    slip.returns.push(id);
    this.addSlip(back);
    return back;
  }

  /** What is owed on the sale is taken off first. The rest goes back as money, against the payments it came from, oldest first. */
  #payBack(slip, back, refunds) {
    const owed = this.owedOn(slip);
    const offAccount = Math.min(owed, 0 - back.total);
    let seq = 0;
    const give = (means, amount, of) => this.addPay(back, { kind: 'Refund', means, amount, date: back.date, shift: back.shift, seq: ++seq, clock: back.clock, of });
    if (offAccount > 0) {
      give('OnCredit', offAccount);
      slip.account.push({ date: back.date, amount: 0 - offAccount, slip: back.id });
    }
    back.offAccount = offAccount;
    let left = 0 - back.total - offAccount;
    back.refunded = left;
    const paid = this.refundable(slip);
    for (const { means, amount } of refunds ?? []) {
      let part = Math.min(amount ?? left, left);
      left -= part;
      for (const source of paid) {
        const now = Math.min(source.left, part);
        if (now <= 0) continue;
        source.left -= now;
        source.pay.refunded = (source.pay.refunded ?? 0) + now;
        part -= now;
        give(means, now, source.pay.id);
      }
    }
  }

  refundable(slip) {
    return slip.pays.filter((pay) => !pay.isVoid && isMoney(pay) && !PAID_BACK.has(pay.kind)).map((pay) => ({ pay, left: pay.amount - (pay.refunded ?? 0) }));
  }

  /** The sale is undone on its own day: the goods come back at what they left with. */
  undo(slip) {
    for (const line of slip.lines) {
      this.#bookLine(slip, line, -1);
      if (!this.items.get(line.item).tracked) continue;
      this.#bookGoods(slip.date, 'Till', this.come(line.item, slip.place, line.qty * line.factor, line.stock, { date: slip.date, kind: 'SaleVoid' }), BOOKS.soldGoods);
    }
    for (const pay of slip.pays) {
      if (pay.kind === 'Deposit') this.book(slip.date, 'Till', `${BOOKS.deposits}|${slip.customer}`, 0 - pay.amount);
      pay.isVoid = true;
      this.#bookPay(slip, pay, -1);
    }
    slip.account = null;
    slip.state = 'Voided';
    if (slip.use) this.use(slip.use, -1);
  }

  owedOn(slip, day = '9999-12-31') {
    return sum((slip.account ?? []).filter((entry) => entry.date <= day), (entry) => entry.amount);
  }

  /** The open sales of one customer at the end of a day, the one that is due first in front. */
  accountsOf(customer, day) {
    const rows = (this.onAccount.get(customer) ?? []).map((id) => this.slips.get(id)).filter((slip) => slip.account).map((slip) => ({ slip, owed: this.owedOn(slip, day) })).filter((row) => row.owed !== 0);
    return rows.sort((a, b) => (`${a.slip.due}${a.slip.number}` < `${b.slip.due}${b.slip.number}` ? -1 : 1));
  }

  owedBy(customer, day) {
    return sum(this.accountsOf(customer, day), (row) => row.owed);
  }

  /** Goods sold less goods brought back, of one sale, at the end of a day. */
  goodsOf(slip, day) {
    return slip.total + sum(slip.returns.map((id) => this.slips.get(id)).filter((back) => back.date <= day), (back) => back.total);
  }

  slipsIn(from, to) {
    const found = [];
    for (let day = from; day <= to; day = plus(day, 1)) for (const id of this.slipsOn.get(day) ?? []) found.push(this.slips.get(id));
    return found;
  }

  paysIn(from, to) {
    const found = [];
    for (let day = from; day <= to; day = plus(day, 1)) found.push(...(this.paysOn.get(day) ?? []));
    return found.filter(({ pay }) => !pay.isVoid);
  }

  // --- Suppliers

  /** What each delivery still owes at the end of a day: payments that name a bill first, then returns and other payments to the bill that is due first. */
  billsAt(supplier, day = '9999-12-31') {
    const all = (this.bills.get(supplier) ?? []).map((id) => this.receipts.get(id)).filter((receipt) => receipt.date <= day);
    const bills = all.filter((receipt) => receipt.kind === 'Receipt').sort((a, b) => (`${a.due}${a.number}` < `${b.due}${b.number}` ? -1 : 1)).map((receipt) => ({ receipt, left: receipt.total }));
    let loose = 0 - sum(all.filter((receipt) => receipt.kind === 'Return'), (receipt) => receipt.total);
    for (const pay of this.paysTo(supplier, day)) {
      const bill = bills.find((one) => one.receipt.id === pay.receipt);
      const used = bill ? Math.min(bill.left, pay.amount) : 0;
      if (bill) bill.left -= used;
      loose += pay.amount - used;
    }
    for (const bill of bills) {
      const used = Math.min(bill.left, loose);
      bill.left -= used;
      loose -= used;
    }
    return { bills, ahead: loose };
  }

  paysTo(supplier, day = '9999-12-31') {
    return [...this.supplierPays.values()].filter((pay) => pay.supplier === supplier && !pay.isVoid && pay.date <= day);
  }

  owedTo(supplier, day) {
    const { bills, ahead } = this.billsAt(supplier, day);
    return sum(bills, (bill) => bill.left) - ahead;
  }

  addReceipt(receipt) {
    this.receipts.set(receipt.id, receipt);
    push(this.bills, receipt.supplier, receipt.id);
    receipt.total = sum(receipt.lines, (line) => line.total);
    for (const line of receipt.lines) {
      this.book(receipt.date, 'Stock', `${BOOKS.payable}|${receipt.supplier}`, 0 - line.total);
      this.book(receipt.date, 'Stock', BOOKS.inputVat, line.vat);
      this.book(receipt.date, 'Stock', BOOKS.goods, line.stock);
      this.book(receipt.date, 'Stock', this.items.get(line.item).tracked ? BOOKS.soldGoods : BOOKS.supplies, line.total - line.vat - line.stock);
    }
  }

  addSupplierPay(pay) {
    this.supplierPays.set(pay.id, pay);
    this.#bookSupplierPay(pay, 1);
    if (pay.shift) this.shifts.get(pay.shift).outs.push(pay);
  }

  #bookSupplierPay({ date, amount, means, supplier }, sign) {
    this.book(date, 'Stock', `${BOOKS.payable}|${supplier}`, amount * sign);
    this.book(date, 'Stock', means === 'Cash' ? BOOKS.cash : means === 'EWallet' ? BOOKS.eWallet : BOOKS.bank, (0 - amount) * sign);
  }

  voidSupplierPay(pay) {
    pay.isVoid = true;
    this.#bookSupplierPay(pay, -1);
  }

  /** Goods that move without a sale or a delivery. A move that arrives from elsewhere in the shop changes the books only by its fix. */
  moved(day, kind, value, reason) {
    const against = { Opening: BOOKS.capital, Adjust: reason === 'OwnUse' ? BOOKS.supplies : BOOKS.stockLoss, Count: BOOKS.stockLoss, Issue: BOOKS.supplies, IssueBack: BOOKS.supplies }[kind] ?? BOOKS.soldGoods;
    this.#bookGoods(day, 'Stock', value, against);
  }

  /** Goods that come in and find the shelf below nothing: what they cost goes where they came from, and the fix to the cost of what was sold. */
  movedIn(day, kind, value, fix, reason) {
    this.moved(day, kind, value - fix, reason);
    if (fix !== 0) this.#bookGoods(day, 'Stock', fix, BOOKS.soldGoods);
  }

  // --- Drawers

  drawer(shift) {
    const net = (wanted) => sum(shift.pays.filter(({ pay }) => !pay.isVoid && wanted(pay)), ({ pay }) => signed(pay));
    const cashOuts = sum(shift.outs.filter((out) => !out.isVoid && !out.isCheque), (out) => out.amount);
    const chequeOuts = sum(shift.outs.filter((out) => !out.isVoid && out.isCheque), (out) => out.amount);
    const back = 0 - sum(shift.pays.filter(({ pay }) => !pay.isVoid && pay.means === 'Cash' && PAID_BACK.has(pay.kind)), ({ pay }) => signed(pay));
    const cash = net((pay) => pay.means === 'Cash');
    return {
      cashIn: cash + back, cashOut: back, takenOut: cashOuts, cash: shift.opening + cash - cashOuts, card: net((pay) => pay.means === 'Card'), cheque: net((pay) => pay.means === 'Cheque') - chequeOuts,
      other: net((pay) => ['EWallet', 'BankTransfer'].includes(pay.means)),
    };
  }

  closeDrawer(shift, counted) {
    shift.counted = counted;
    shift.isOpen = false;
    const over = counted - this.drawer(shift).cash;
    this.book(shift.date, 'Till', BOOKS.cash, over);
    this.book(shift.date, 'Till', BOOKS.overShort, 0 - over);
    return over;
  }

  /** The months that hold something and are over. */
  monthsBefore(day) {
    return [...new Set([...this.wanted.keys(), ...this.ledger.keys()].map(monthOf))].filter((month) => month < monthOf(day)).sort();
  }
}
