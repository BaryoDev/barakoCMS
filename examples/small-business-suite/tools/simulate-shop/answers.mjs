// How each figure is asked for, which numbers of the answer count, and what they should be. `read` asks the suite, `shape` brings the answer to whole numbers, `own` adds the same up from the record.
import * as books from '../../web/parts/books/reports.mjs';
import { daysLeft } from '../../web/parts/books/screens/posting.mjs';
import * as stock from '../../web/parts/inventory/reports.mjs';
import { readStock, readSuppliers, stockMovement } from '../../web/parts/inventory/screens/data.mjs';
import * as till from '../../web/parts/pos/reports.mjs';
import { tillDay, tillSales } from '../../web/parts/pos/screens/report-data.mjs';
import { salesOf, totalsOf } from '../../web/parts/pos/screens/sale-data.mjs';
import { accountStatement, owedAccount, owedAccounts } from '../../web/parts/shared/owed.mjs';
import * as own from './expected.mjs';
import { cents, monthOf, partOf, plus, sum, thousandths } from './numbers.mjs';
import { isMoney, signed } from './record.mjs';

const AGES = ['notDue', 'days30', 'days60', 'days90', 'over90', 'total'];
const FIGURES = ['sold', 'returned', 'discount', 'total', 'vat', 'net', 'cost', 'profit'];
const VAT = ['vatable', 'vat', 'zeroRated', 'exempt', 'lessVat', 'statutoryDiscount', 'otherDiscount', 'total'];
const BOUGHT = ['received', 'returned', 'inputVat', 'net', 'total'];
const DRAWER = ['opening', 'cashIn', 'cashOut', 'takenOut', 'expected', 'counted', 'overShort'];
const CASH = ['openingCash', 'cashIn', 'cashOut', 'takenOutCash', 'addedBetween', 'takenBetween', 'handedOver', 'expectedCash', 'countedCash', 'overShort'];

const orNull = (amount) => (amount === null || amount === undefined ? null : cents(amount));
const money = (row, fields) => Object.fromEntries(fields.map((field) => [field, orNull(row[field])]));
const pieces = (row, fields) => Object.fromEntries(fields.map((field) => [field, thousandths(row[field])]));
const by = (rows, keyOf, of) => Object.fromEntries(rows.map((row, i) => [keyOf(row), of(row, i)]));
const mapped = (rows, of) => Object.fromEntries(Object.entries(rows).map(([key, row]) => [key, of(row, key)]));
const costOf = (amount) => Math.round(Number(amount ?? 0) * 10000);
const pick = (row, fields) => Object.fromEntries(fields.map((field) => [field, row[field]]));
const tenthsOf = (margin) => (margin === null ? null : Math.round(margin * 10000));

const saleRow = (row) => ({ sales: row.sales, customers: row.customers, ...money(row, FIGURES), margin: tenthsOf(row.margin) });
const saleRows = (keyOf, more = () => ({})) => ({ rows, total }) => ({ rows: by(rows, keyOf, (row) => ({ ...saleRow(row), ...more(row) })), total: saleRow(total) });
const pageRow = (row) => ({ ...money(row, FIGURES), margin: tenthsOf(row.margin), gross: cents(row.gross), less: cents(row.less), sales: row.sales, items: thousandths(row.items), noCost: row.noCost });
const linesIn = (record, { from, to }) => own.linesOf(record.slipsIn(from, to));

const salesBy = (read, keyIn, keyOf, more, ownMore) => ({
  read, shape: saleRows(keyIn, more), own: (record, args, shop) => { const lines = linesIn(record, args); return { rows: own.grouped(lines, (one) => keyOf(one, shop), ownMore), total: own.salesFigures(lines) }; },
});
const nameOf = (shop, user) => shop.users[user].name;

/** Entries under each other with the balance after each: how many a day, what they come to and what is left then. The balance must follow from the entries. */
function running({ opening, rows, closing }) {
  let balance = cents(opening);
  const days = {};
  for (const row of rows) {
    balance += cents(row.amount);
    const [count, amount] = days[row.date] ?? [0, 0];
    days[row.date] = [count + 1, amount + cents(row.amount), cents(row.balance)];
    if (cents(row.balance) !== balance) days[`${row.date} does not follow`] = [balance, cents(row.balance)];
    if (row.charge !== undefined && cents(row.charge) - cents(row.payment) !== cents(row.amount)) days[`${row.date} on the wrong side`] = [cents(row.charge), cents(row.payment)];
  }
  return { opening: cents(opening), days, closing: cents(closing) };
}

/** Money of a drawer, a day or a shift that was closed, as all of them say it. */
const drawerMoney = (row) => ({
  ...money(row, ['openingCash', 'cashIn', 'cashOut', 'takenOutCash', 'refunds']), deposits: money(row.deposits, ['taken', 'used', 'returned']), takenOut: sum(row.takenOut, (one) => cents(one.amount)),
  byMeans: by(row.byMeans, (one) => one.means, (one) => [one.count, ...['received', 'paidOut', 'net'].map((field) => cents(one[field]))]), byKind: by(row.byKind, (one) => one.kind, (one) => [one.count, cents(one.amount)]),
});
/** The cash of all shifts of a day as one. */
const dayCash = (cash) => ({ ...money(cash, CASH), ...drawerMoney(cash), handovers: cash.handovers.map((one) => ['counted', 'opened', 'change'].map((field) => cents(one[field]))) });
/** Rows of { in, out, balance } or { debit, credit, balance } must lead from the opening to the closing amount. */
function follows(opening, rows, sign, [more, less]) {
  let balance = cents(opening);
  return rows.every((row) => { balance += sign * (cents(row[more]) - cents(row[less])); return cents(row.balance) === balance; });
}
const addsUp = ({ groups, total }) => groups.every((group) => sum(group.rows, (row) => cents(row.amount)) === cents(group.total)) && sum(groups, (group) => cents(group.total)) === cents(total);

// --- What customers owe

const accountRow = (row) => ({
  ...money(row, ['owed', 'late', 'charged', 'paid', ...AGES.slice(0, 5)]), left: orNull(row.left), items: by(row.items, (item) => item.id, (item) => ({ ...money(item, ['charged', 'paid', 'owed']), bills: sum(item.bills, (bill) => cents(bill.owed)), due: item.due })),
});
const NOTHING_OWED = { ...own.aged([], '2000-01-01'), sales: {} };
function ownAccount(record, id, row = NOTHING_OWED) {
  const { limit } = record.customers.get(id);
  const sales = Object.values(row.sales);
  return {
    owed: row.total, late: row.total - row.notDue, charged: sum(sales, (sale) => sale.goods), paid: sum(sales, (sale) => sale.paid), ...pick(row, AGES.slice(0, 5)), left: limit === null ? null : limit - row.total,
    items: mapped(row.sales, (sale) => ({ charged: sale.goods, paid: sale.paid, owed: sale.owed, bills: sale.owed, due: sale.due })),
  };
}
const SUMS = ['owed', 'late', 'charged', 'paid', ...AGES.slice(0, 5)];

const customers = {
  receivables: {
    read: (store, { date }, ctx) => till.receivables(store, { date }, ctx), own: (record, { date }) => own.receivables(record, date),
    shape: ({ rows, totals }) => ({ rows: by(rows, (row) => row.customer, (row) => ({ ...money(row, AGES), sales: by(row.sales, (sale) => sale.id, (sale) => ({ ...money(sale, ['goods', 'paid', 'owed']), due: sale.due })) })), totals: money(totals, AGES) }),
  },
  accounts: {
    read: (store, { date }, ctx) => owedAccounts(store, { date, all: true }, ctx), shape: ({ rows, totals }) => ({ rows: by(rows, (row) => row.id, accountRow), totals: money(totals, SUMS) }),
    own(record, { date }) {
      const { rows } = own.receivables(record, date);
      const mine = Object.fromEntries([...record.customers.keys()].map((id) => [id, ownAccount(record, id, rows[id])]));
      return { rows: mine, totals: Object.fromEntries(SUMS.map((field) => [field, sum(Object.values(mine), (row) => row[field])])) };
    },
  },
  account: { read: (store, { customer, date }, ctx) => owedAccount(store, { id: customer, date }, ctx), shape: ({ account }) => accountRow(account), own: (record, { customer, date }) => ownAccount(record, customer, own.receivables(record, date).rows[customer]) },
  credit: {
    read: (store, { customer }) => till.customerCredit(store, { customer }), shape: (row) => money(row, ['limit', 'owed', 'left']),
    own: (record, { customer }) => { const [{ limit }, owed] = [record.customers.get(customer), record.owedBy(customer)]; return { limit, owed, left: limit === null ? null : limit - owed }; },
  },
  statement: { read: (store, { customer, from, to }, ctx) => accountStatement(store, { id: customer, from, to }, ctx), shape: running, own: (record, { customer, from, to }) => own.statement(record, customer, from, to) },
  tillStatement: { read: (store, { customer, from, to }) => till.customerStatement(store, { customer, from, to }), shape: running, own: (record, { customer, from, to }) => own.statement(record, customer, from, to) },
};

// --- The till

const waiting = (record, kind) => [...record.open].map((id) => record.slips.get(id)).filter((slip) => slip.kind === kind);
const depositOf = (slip) => sum(slip.pays, (pay) => (pay.kind === 'Deposit' ? pay.amount : 0));
const waysOf = (slips, from, to) => Object.fromEntries(Object.entries(own.paidAtOnce(slips, from, to)).filter(([, amount]) => amount !== 0));
const restOf = (slips, from, to) => sum(slips.filter(own.isCounted), (slip) => slip.total) - sum(Object.values(own.paidAtOnce(slips, from, to)));
const countOf = (slips, means, { from, to }) => sum(slips.filter(own.isCounted), (slip) => {
  const pays = slip.pays.filter((pay) => !pay.isVoid && !pay.isLater && pay.date >= from && pay.date <= to);
  return means === 'Paid earlier as deposits' ? Number(slip.total !== sum(pays, signed)) : pays.filter((pay) => pay.means === means).length;
});
const amounts = (pairs) => Object.fromEntries(pairs.map(([name, amount]) => [name, cents(amount)]).filter(([, amount]) => amount !== 0));

function ownPage(record, { date, cashier }) {
  const slips = record.slipsIn(date, date).filter((slip) => cashier === undefined || slip.cashier === cashier);
  const lines = own.linesOf(slips);
  const voided = slips.filter((slip) => slip.state === 'Voided');
  const { cash, account, drawers } = own.day(record, date);
  const shifts = Object.fromEntries(Object.entries(drawers).filter(([id]) => cashier === undefined || record.shifts.get(id).user === cashier));
  return {
    ...own.dayRow(lines), vatSummary: own.vatOf(lines), ways: waysOf(slips, date, date), rest: restOf(slips, date, date), returns: slips.filter((slip) => slip.kind === 'Return').length, voided: { count: voided.length, amount: sum(voided, (slip) => slip.total) },
    cash: cashier === undefined ? cash : null, collected: cashier === undefined ? account.collected : null, shifts,
  };
}
const page = {
  shape: (row) => ({
    ...pageRow(row), vatSummary: money(row.vatSummary, VAT), ways: amounts(row.ways), rest: cents(row.rest), returns: row.returns, voided: { count: row.voided.count, amount: cents(row.voided.amount) }, cash: row.cash && dayCash(row.cash), collected: orNull(row.collected),
    shifts: by(row.shifts, (one) => one.id, (one) => money(one, DRAWER)),
  }), own: ownPage,
};

const FOUR = ['cash', 'card', 'cheque', 'other'];
const shiftMoney = (row) => ({
  ...drawerMoney(row), cheques: [row.cheques.length, sum(row.cheques, (one) => cents(one.amount))], expected: money(row.expected, FOUR), expectedCash: cents(row.expectedCash), overShort: orNull(row.overShort), counted: row.counted && uncounted(money(row.counted, FOUR), row), differences: row.differences && mapped(money(row.differences, FOUR), (amount) => amount ?? 0),
  payments: Array.isArray(row.payments) ? [row.payments.length, sum(row.payments, (pay) => cents(pay.Amount))] : undefined,
});
/** Slips that nobody counted say so by being empty. */
const uncounted = (counted, { expected }) => Object.fromEntries(FOUR.map((means) => [means, counted[means] ?? cents(expected[means])]));

const COUNTS = ['sales', 'customers', 'returns', 'voided', 'parked'];
const tills = {
  day: {
    read: (store, { date }) => till.dayReport(store, { date }), own: (record, { date }) => ({ ...own.day(record, date), toRooms: 0 }),
    shape: (row) => ({
      counts: pick(row.counts, COUNTS), ...money(row, FIGURES), margin: tenthsOf(row.margin), vatSummary: money(row.vatSummary, VAT), byMeans: by(row.byMeans, (one) => one.means, (one) => [one.count, ...['received', 'paidOut', 'net'].map((field) => cents(one[field]))]),
      byKind: by(row.byKind, (one) => one.kind, (one) => [one.count, cents(one.amount)]), money: cents(row.money), account: money(row.account, ['added', 'collected']), deposits: money(row.deposits, ['net', 'released']),
      drawers: by(row.drawers, (one) => one.id, (one) => money(one, DRAWER)), cash: dayCash(row.cash), toRooms: cents(row.toRooms), check: cents(row.check),
    }),
  },
  dayPage: { read: (store, { date }) => tillDay(store, { date }), shape: page.shape, own: (record, { date }) => ownPage(record, { date }) },
  cashierPage: { read: (store, { date, cashier }, ctx, shop) => tillDay(store, { date, cashier: shop.staff(cashier) }), ...page },
  shift: {
    read: (store, { id }) => till.shiftReport(store, { shift: id }),
    shape: (row) => ({
      ...shiftMoney(row), saved: row.saved && { ...shiftMoney(row.saved), payments: row.saved.payments }, countedCash: orNull(row.countedCash), opening: cents(row.opening.cash), sales: pick(row.sales, ['count', 'voided', 'returns', 'parked']), stored: row.shift.CountedCash === undefined ? null : [row.shift.CountedCash, row.shift.OverShort].map(cents),
    }),
    own(record, { id }) {
      const shift = record.shifts.get(id);
      const drawer = record.drawer(shift);
      const slips = record.slipsIn(shift.date, shift.date).filter((slip) => slip.shift === shift.id);
      const pays = shift.pays.filter(({ pay }) => !pay.isVoid);
      const sales = slips.filter((slip) => slip.kind !== 'Return');
      const cheques = pays.filter(({ pay }) => pay.means === 'Cheque');
      const expected = pick(drawer, FOUR);
      const overShort = shift.isOpen ? null : shift.counted - drawer.cash;
      const both = {
        ...own.drawerMoney([shift]), cheques: [cheques.length, sum(cheques, ({ pay }) => signed(pay))], expected, expectedCash: drawer.cash, overShort, counted: shift.isOpen ? null : { ...expected, cash: shift.counted }, differences: shift.isOpen ? null : { cash: overShort, card: 0, cheque: 0, other: 0 },
      };
      return {
        ...both, payments: [pays.length, sum(pays, ({ pay }) => pay.amount)], countedCash: shift.isOpen ? null : shift.counted, saved: shift.isOpen ? null : { ...both, payments: pays.length }, opening: shift.opening, stored: shift.isOpen ? null : [shift.counted, overShort],
        sales: { count: sales.filter(own.isCounted).length, voided: sales.filter((slip) => slip.state === 'Voided').length, returns: slips.length - sales.length, parked: [...record.open].filter((one) => record.slips.get(one).heldBy === shift.id).length },
      };
    },
  },
  held: { read: (store) => till.parkedTickets(store), shape: ({ rows }) => by(rows, (row) => row.id, (row) => cents(row.total)), own: (record) => Object.fromEntries(waiting(record, 'Sale').map((slip) => [slip.id, slip.total])) },
  layaways: {
    read: (store) => till.layaways(store), shape: ({ rows, totals }) => ({ rows: by(rows, (row) => row.id, (row) => money(row, ['total', 'paid', 'left'])), totals: money(totals, ['total', 'paid', 'left']) }),
    own(record) {
      const rows = waiting(record, 'Layaway').map((slip) => [slip.id, { total: slip.total, paid: depositOf(slip), left: slip.total - depositOf(slip) }]);
      return { rows: Object.fromEntries(rows), totals: Object.fromEntries(['total', 'paid', 'left'].map((field) => [field, sum(rows, ([, row]) => row[field])])) };
    },
  },
  soldList: {
    async read(store, { from, to }) { const { rows } = await salesOf(store, { from, to }); return { rows, sums: totalsOf(rows) }; },
    shape: ({ rows, sums }) => ({
      rows: by(rows, (row) => row.id, (row) => ({ total: cents(row.total), stored: cents(row.Total), vat: cents(row.vat), discount: cents(row.discount), items: thousandths(row.items), paid: cents(sum(row.paid, (one) => Number(one.amount))) })),
      count: sums.count, returns: sums.returns, total: cents(sums.total), methods: amounts(sums.methods),
    }),
    own(record, { from, to }) {
      const slips = record.slipsIn(from, to);
      const counted = slips.filter(own.isCounted);
      const rest = restOf(slips, from, to);
      const linesIn_ = (slip) => slip.lines?.map((line) => ({ slip, line })) ?? [];
      return {
        rows: Object.fromEntries(slips.map((slip) => [slip.id, {
          total: slip.total, stored: slip.lines ? slip.total : 0, vat: sum(linesIn_(slip), ({ line }) => line.amounts.vat), discount: sum(linesIn_(slip), ({ line }) => line.amounts.discount), items: own.itemsOf(linesIn_(slip)), paid: sum(slip.pays.filter((pay) => !pay.isVoid && !pay.isLater && pay.date >= from && pay.date <= to), signed),
        }])),
        count: counted.filter((slip) => slip.kind !== 'Return').length, returns: counted.filter((slip) => slip.kind === 'Return').length, total: sum(counted, (slip) => slip.total), methods: { ...waysOf(slips, from, to), ...(rest !== 0 && { 'Paid earlier as deposits': rest }) },
      };
    },
  },
  sold: {
    read: (store, { from, to }) => tillSales(store, { from, to }),
    shape: ({ all, methods, cashiers, days, items }) => ({
      all: pageRow(all), cashiers: by(cashiers, (row) => row.name, pageRow), days: by(days, (row) => row.id, pageRow), items: by(items, (row) => row.id, (row) => ({ ...pageRow(row), qty: thousandths(row.qty), onHand: row.onHand === null ? null : thousandths(row.onHand) })),
      methods: by(methods.filter((row) => !row.isSubtotal && cents(row.amount) !== 0), (row) => row.id, (row) => [row.count, cents(row.amount)]), subtotals: by(methods.filter((row) => row.isSubtotal && cents(row.amount) !== 0), (row) => row.id, (row) => cents(row.amount)),
    }),
    own(record, args, shop) {
      const lines = linesIn(record, args);
      const rowsBy = (keyOf, more = () => ({})) => Object.fromEntries([...Map.groupBy(lines, keyOf)].map(([key, list]) => [key, { ...own.dayRow(list), ...more(key, list) }]));
      const all = record.slipsIn(args.from, args.to);
      const methods = {};
      const subtotals = {};
      for (const [user, slips] of Map.groupBy(all, (slip) => slip.cashier)) {
        if (user === undefined) continue;
        for (const [means, amount] of Object.entries({ ...waysOf(slips, args.from, args.to), 'Paid earlier as deposits': restOf(slips, args.from, args.to) })) {
          if (amount === 0) continue;
          methods[`${means}|${nameOf(shop, user)}`] = [countOf(slips, means, args), amount];
          subtotals[means] = (subtotals[means] ?? 0) + amount;
        }
      }
      const onHand = (item) => (record.items.get(item).tracked ? sum([...record.levels.values()].filter((level) => level.item === item), (level) => level.qty) : null);
      return {
        all: own.dayRow(lines), cashiers: rowsBy(({ slip }) => nameOf(shop, slip.cashier)), days: rowsBy(({ slip }) => slip.date), items: rowsBy(({ line }) => line.item, (item, list) => ({ ...own.piecesOf(list), onHand: onHand(item) })),
        methods, subtotals: Object.fromEntries(Object.entries(subtotals).filter(([, amount]) => amount !== 0)),
      };
    },
  },
  byDay: salesBy((store, { from, to }) => till.salesByDay(store, { from, to }), (row) => row.date, ({ slip }) => slip.date),
  byCategory: salesBy((store, { from, to }) => till.salesByCategory(store, { from, to }), (row) => row.category, ({ line }, { record }) => record.items.get(line.item).category),
  byCashier: salesBy((store, { from, to }) => till.salesByCashier(store, { from, to }), (row) => row.name, ({ slip }, shop) => nameOf(shop, slip.cashier)),
  byItem: salesBy((store, { from, to }) => till.salesByItem(store, { from, to }), (row) => row.item, ({ line }) => line.item, (row) => ({ qty: thousandths(row.qty) }), own.piecesOf),
  byPrice: salesBy((store, { from, to }) => till.salesByItem(store, { from, to, byPrice: true }), (row) => `${row.item}|${row.priceUnit}|${costOf(row.price)}`, ({ line }) => `${line.item}|${line.unitName}|${line.paidEach ?? line.price * 100}`, (row) => ({ qty: thousandths(row.qty) }), own.piecesOf),
  byProfit: salesBy((store, { from, to }) => till.profitByItem(store, { from, to }), (row) => row.item, ({ line }) => line.item, (row) => ({ qty: thousandths(row.qty) }), own.piecesOf),
  byHour: salesBy((store, { from, to }) => till.hourlySales(store, { from, to }), (row) => row.hour, ({ slip }) => slip.clock),
  byMeans: {
    read: (store, { from, to }) => till.salesByMeans(store, { from, to }),
    shape: ({ rows, total }) => ({ rows: by(rows, (row) => row.means, (row) => [row.count, ...['received', 'refunded', 'net'].map((field) => cents(row[field]))]), total: money(total, ['received', 'refunded', 'net']) }),
    own(record, { from, to }) {
      const pays = record.paysIn(from, to);
      const rows = own.byWay(pays, (pay) => pay.means);
      const all = own.byWay(pays.filter(({ pay }) => isMoney(pay)), () => 'all').all ?? [0, 0, 0, 0];
      return { rows, total: { received: all[1], refunded: all[2], net: all[3] } };
    },
  },
  discounts: {
    read: (store, { from, to }) => till.discountRegister(store, { from, to }),
    shape: ({ rows, totals }) => ({ rows: by(rows, (row) => row.id, (row) => ({ ...money(row, ['gross', 'lessVat', 'discount', 'total']), qty: thousandths(row.qty), covered: row.kind === 'None' ? 0 : cents(row.basicCovered), kind: row.kind, id: row.idNumber })), totals: by(totals, (row) => row.kind, (row) => ({ count: row.count, ...money(row, ['gross', 'lessVat', 'discount']) })) }),
    own(record, args) {
      const cut = linesIn(record, args).filter(({ line }) => line.amounts.discount !== 0 || line.amounts.lessVat !== 0);
      const sums = (list) => ({ count: list.length, ...Object.fromEntries(['gross', 'lessVat', 'discount'].map((field) => [field, sum(list, ({ line }) => line.amounts[field])])) });
      return {
        rows: Object.fromEntries(cut.map(({ line }) => [line.id, { gross: line.amounts.gross, lessVat: line.amounts.lessVat, discount: line.amounts.discount, total: line.amounts.total, qty: line.qty, covered: line.of ? 0 : line.covered ?? 0, kind: line.discountKind, id: line.discountId ?? '' }])),
        totals: Object.fromEntries([...Map.groupBy(cut, ({ line }) => line.discountKind)].map(([kind, list]) => [kind, sums(list)])),
      };
    },
  },
  returnsAndVoids: {
    read: (store, { from, to }) => till.returnsAndVoids(store, { from, to }),
    shape: ({ returns, voids, dropped, lowered, totals }) => ({ ...mapped({ returns, voids, dropped }, (rows) => by(rows, (row) => row.id, (row) => cents(row.amount))), lowered: by(lowered, (row) => row.id, (row) => [cents(row.listPrice), cents(row.price), thousandths(row.qty)]), totals: money(totals, ['returns', 'voids']) }),
    own(record, args) {
      const slips = record.slipsIn(args.from, args.to);
      const part = (wanted, sign = 1) => Object.fromEntries(slips.filter(wanted).map((slip) => [slip.id, sign * slip.total]));
      const [returns, voids] = [part((slip) => slip.kind === 'Return', -1), part((slip) => slip.state === 'Voided')];
      const lowered = own.linesOf(slips).filter(({ line }) => !line.of && line.price < line.list);
      return { returns, voids, dropped: part((slip) => slip.state === 'Cancelled'), lowered: Object.fromEntries(lowered.map(({ line }) => [line.id, [line.list, line.price, line.qty]])), totals: { returns: sum(Object.values(returns)), voids: sum(Object.values(voids)) } };
    },
  },
};

// --- Goods

const levelRow = (row) => ({ qty: thousandths(row.qty), value: cents(row.value), average: costOf(row.average) });
const keyOfLevel = (row) => `${row.item}|${row.location}`;
const notEmpty = (rows) => Object.fromEntries(Object.entries(rows).filter(([, row]) => row.qty !== 0 || row.value !== 0));
const levels = {
  shape: ({ rows, totals }) => ({ rows: notEmpty(by(rows, keyOfLevel, levelRow)), total: cents(totals.value), items: totals.items, reserved: held(rows) }),
  own: (record, { date }, shop) => { const rows = own.stock(record, date); return { rows, total: sum(Object.values(rows), (row) => row.value), items: record.levels.size, reserved: ownHeld(shop) }; },
};
const held = (rows) => Object.fromEntries(rows.filter((row) => row.reserved !== 0).map((row) => [keyOfLevel(row), thousandths(row.reserved)]));
const ownHeld = ({ record, ids }) => Object.fromEntries([...record.putAside(ids.store)].map(([item, qty]) => [`${item}|${ids.store}`, qty]));

const goods = {
  stockNow: { read: (store) => stock.stockOnHand(store), shape: levels.shape, own: (record, args, shop) => levels.own(record, {}, shop) },
  stockAt: { read: (store, { date }) => stock.stockOnHand(store, { date }), ...levels },
  valuation: {
    read: (store, { date }) => stock.valuation(store, { date }),
    shape: ({ rows, byCategory, total }) => ({ rows: notEmpty(by(rows, keyOfLevel, levelRow)), byCategory: by(byCategory.filter((row) => row.value !== 0), (row) => row.category, (row) => [cents(row.value), row.items]), total: cents(total) }),
    own(record, { date }) {
      const rows = own.stock(record, date);
      const names = new Map([...record.items.values()].map((item) => [item.category, item.categoryName]));
      return { rows, byCategory: Object.fromEntries(Object.entries(own.stockByCategory(record, date)).map(([id, value]) => [names.get(id), [value, [...record.levels.values()].filter((level) => record.items.get(level.item).category === id).length]])), total: sum(Object.values(rows), (row) => row.value) };
    },
  },
  stockList: {
    read: (store) => readStock(store, {}),
    shape: ({ rows }) => by(rows, (row) => row.id, (row) => ({ ...pieces(row, ['here', 'reserved', 'onOrder', 'expected']), value: cents(row.value), cost: costOf(row.cost), priceValue: cents(row.priceValue), mark: row.mark?.words ?? '', by: Object.values(row.by).map(thousandths).filter((qty) => qty !== 0).sort() })),
    own(record, args, shop) {
      const [aside, coming] = [record.putAside(shop.ids.store), own.comingOf(record)];
      return Object.fromEntries([...record.items.values()].filter((item) => item.tracked).map((item) => {
        const mine = [...record.levels.values()].filter((level) => level.item === item.id).sort((a) => (a.place === shop.ids.store ? 1 : -1));
        const [here, value] = [sum(mine, (level) => level.qty), sum(mine, (level) => level.value)];
        const cost = here > 0 ? partOf(value, 100000, here) : mine.find((level) => level.average > 0)?.average ?? item.cost;
        const mark = here < 0 ? 'Below zero' : here === 0 ? 'None left' : here <= item.reorderAt ? 'Low' : '';
        const onOrder = coming.get(item.id) ?? 0;
        return [item.id, { here, reserved: aside.get(item.id) ?? 0, onOrder, expected: here + onOrder, value, cost, priceValue: partOf(here, item.price, 1000), mark, by: mine.map((level) => level.qty).filter((qty) => qty !== 0).sort() }];
      }));
    },
  },
  card: {
    read: (store, { level, from, to }) => stock.stockCard(store, { item: level.item, location: level.place, from, to }),
    shape: ({ opening, rows, closing }) => ({ opening: [thousandths(opening.qty), cents(opening.value)], rows: rows.map((row) => [row.date, row.kind, thousandths(row.in) - thousandths(row.out), cents(row.value), cents(row.costFix), thousandths(row.balance), cents(row.valueAfter)]), closing: [thousandths(closing.qty), cents(closing.value)] }),
    own: (record, { level, from, to }) => own.card(record, level.key, from, to),
  },
  checkStock: { read: (store) => stock.checkStock(store), shape: ({ rows, checked, movements, since }, args, { record }) => ({ rows, checked, movements: movements + (since ? record.moves.filter(({ date }) => date <= since).length : 0) }), own: (record) => ({ rows: [], checked: record.levels.size, movements: record.moves.length }) },
  toOrder: { read: (store) => stock.reorder(store), shape: ({ rows }) => by(rows, (row) => row.item, (row) => ({ ...pieces(row, ['qty', 'onOrder', 'expected', 'suggested']), lastCost: costOf(row.lastCost) })), own: (record) => own.toOrder(record) },
  orders: {
    read: (store) => stock.purchaseOrders(store), own: (record) => own.orders(record),
    shape: ({ rows }) => by(rows, (row) => row.id, (row) => ({ total: cents(row.total), lines: by(row.lines, (line) => line.id, (line) => [thousandths(line.received), thousandths(line.left)]) })),
  },
  movement: {
    read: (store, { from, to }) => stockMovement(store, { from, to }), own: (record, { from, to }) => ({ moved: 0, ...own.movement(record, from, to) }),
    shape: ({ rows, moved }) => ({ moved: moved - rows.filter((row) => row.moves > 0).length, ...Object.fromEntries(rows.map((row) => [row.id, { ...pieces(row, ['start', 'bought', 'sold', 'other', 'end']), value: cents(row.value), moves: row.moves }]).filter(([, row]) => row.moves > 0 || row.end !== 0)) }),
  },
  adjustments: {
    read: (store, { from, to }) => stock.adjustments(store, { from, to }), shape: ({ rows, total }) => ({ count: rows.length, alone: rows.filter((row) => row.alone).length, pieces: sum(rows, (row) => thousandths(row.qty)), sum: sum(rows, (row) => cents(row.value)), total: cents(total) }),
    own(record, { from, to }) {
      const own_ = record.moves.filter((move) => ['Adjust', 'Count', 'Issue', 'IssueBack'].includes(move.kind) && move.date >= from && move.date <= to);
      const value = sum(own_, (move) => move.value);
      return { count: own_.length, alone: 0, pieces: sum(own_, (move) => move.qty), sum: value, total: value };
    },
  },
};

// --- Suppliers

const boughtBy = (read, keyIn, keyOf, withPieces) => ({
  read, shape: ({ rows, total }) => ({ rows: by(rows, keyIn, (row) => ({ ...money(row, BOUGHT), ...(withPieces ? { qty: thousandths(row.qty) } : { deliveries: row.deliveries }) })), total: money(total, BOUGHT) }), own: (record, { from, to }) => own.purchases(record, from, to, keyOf, withPieces),
});
const billRow = (bill) => ({ ...money(bill, ['total', 'paid', 'balance']), due: bill.due });
const suppliers = {
  payables: {
    read: (store, { date }, ctx) => stock.payables(store, { date }, ctx), own: (record, { date }) => own.payables(record, date),
    shape: ({ rows, totals }) => ({ rows: by(rows, (row) => row.supplier, (row) => ({ ...money(row, AGES), bills: by(row.bills, (bill) => bill.id, billRow) })), totals: money(totals, AGES) }),
  },
  suppliers: {
    read: (store, args, ctx) => readSuppliers(store, ctx), shape: ({ rows, unnamed }) => ({ '': money(unnamed, ['owed', 'late']), ...by(rows, (row) => row.id, (row) => ({ ...money(row, ['ordered', 'received', 'toCome', 'owed', 'late']), bills: by(row.bills, (bill) => bill.id, billRow) })) }),
    own(record, args, { today }) {
      const { rows } = own.payables(record, today);
      return Object.fromEntries([['', { owed: 0, late: 0 }], ...[...record.suppliers.keys()].map((id) => {
        const lines = [...record.orders.values()].filter((order) => order.state === 'Approved' && order.supplier === id).flatMap((order) => order.lines);
        const worth = (qtyOf) => sum(lines, (line) => partOf(qtyOf(line), line.cost, 100000));
        return [id, { ordered: worth((line) => line.qty), received: worth((line) => line.received), toCome: worth((line) => Math.max(0, line.qty - line.received)), owed: rows[id]?.total ?? 0, late: rows[id] ? rows[id].total - rows[id].notDue : 0, bills: rows[id]?.bills ?? {} }];
      })]);
    },
  },
  supplier: { read: (store, { supplier, from, to }) => stock.supplierStatement(store, { supplier, from, to }), shape: running, own: (record, { supplier, from, to }) => own.supplierStatement(record, supplier, from, to) },
  bySupplier: boughtBy((store, { from, to }) => stock.purchasesBySupplier(store, { from, to }), (row) => row.supplier, ({ receipt }) => receipt.supplier),
  boughtItems: boughtBy((store, { from, to }) => stock.purchasesByItem(store, { from, to }), (row) => row.item, ({ line }) => line.item, true),
};

// --- Books

const trial = {
  shape: ({ rows, totals, balanced }) => ({
    rows: Object.fromEntries(rows.map((row) => [row.code, { opening: cents(row.opening), moved: cents(row.debits) - cents(row.credits), balance: cents(row.debit) - cents(row.credit) }]).filter(([, row]) => row.opening !== 0 || row.moved !== 0)),
    differences: [cents(totals.debits) - cents(totals.credits), cents(totals.debit) - cents(totals.credit)], sides: [cents(totals.debit), cents(totals.credit)], balanced,
  }),
  own(record, { from, to }) {
    const rows = own.trial(record, from, to);
    const side = (sign) => sum(Object.values(rows), (row) => Math.max(0, sign * row.balance));
    return { rows, differences: [0, 0], sides: [side(1), side(-1)], balanced: true };
  },
};
const groupsOf = ({ groups }) => groups.flatMap((group) => group.rows.map((row) => [row.code, cents(row.amount)]));
const papers = (kind, amountOf) => ({
  shape: ({ rows, total }) => ({ rows: by(rows, (row) => row.id, (row) => [cents(row.amount), row.lines ? sum(row.lines, (line) => cents(line.Amount)) : cents(row.fee)]), total: cents(total) }),
  own(record, { from, to }) { const mine = record.papers.filter((one) => one.kind === kind && !one.isVoid && one.date >= from && one.date <= to); return { rows: Object.fromEntries(mine.map((one) => [one.id, [amountOf(one), one.inside]])), total: sum(mine, amountOf) }; },
});
const MONEY_ACCOUNTS = ['1010', '1020', '1030', '1040', '1050'];

const signOf = (account) => (['2', '4'].includes(account[0]) && account !== '4120' ? -1 : 1);

const desk = {
  trial: { read: (store, { from, to }) => books.trialBalance(store, { from, to }), ...trial },
  trialTo: { read: (store, { to }) => books.trialBalance(store, { to }), shape: trial.shape, own: (record, { to }) => trial.own(record, { to }) },
  income: {
    read: (store, { from, to }) => books.incomeStatement(store, { from, to }), own: (record, { from, to }) => ({ ...own.income(record, from, to), isSum: true }),
    shape: ({ income, expenses, netIncome }) => ({ rows: Object.fromEntries([...groupsOf(income), ...groupsOf(expenses)]), isSum: addsUp(income) && addsUp(expenses), income: cents(income.total), expenses: cents(expenses.total), netIncome: cents(netIncome) }),
  },
  sheet: {
    read: (store, { to }) => books.balanceSheet(store, { to }), own: (record, { to }) => { const mine = own.sheet(record, to); return { ...mine, isSum: true, claims: mine.liabilities + mine.equity + mine.currentEarnings }; },
    shape: (row) => ({ assets: cents(row.assets.total), liabilities: cents(row.liabilities.total), equity: cents(row.equity.total), currentEarnings: cents(row.currentEarnings), balanced: row.balanced, isSum: [row.assets, row.liabilities, row.equity].every(addsUp), claims: cents(row.totalLiabilitiesAndEquity) }),
  },
  cashBook: {
    read: (store, { from, to }) => books.cashBook(store, { from, to }), shape: ({ books: rows, totals }) => ({ rows: by(rows.filter((row) => [row.opening, row.closing].some((amount) => cents(amount) !== 0)), (row) => row.code, (row) => [cents(row.opening), cents(row.in) - cents(row.out), cents(row.closing), follows(row.opening, row.rows, 1, ['in', 'out'])]), totals: [cents(totals.opening), cents(totals.in) - cents(totals.out), cents(totals.closing)] }),
    own(record, { from, to }) {
      const rows = Object.entries(own.trial(record, from, to)).filter(([code, row]) => MONEY_ACCOUNTS.includes(code) && (row.opening !== 0 || row.balance !== 0)).map(([code, row]) => [code, [row.opening, row.moved, row.balance, true]]);
      return { rows: Object.fromEntries(rows), totals: [0, 1, 2].map((i) => sum(rows, ([, row]) => row[i])) };
    },
  },
  ledger: {
    read: (store, { account, from, to }) => books.ledger(store, { account, from, to }), shape: ({ opening, rows, closing }, { account }) => [cents(opening), Math.abs(sum(rows, (row) => cents(row.debit) - cents(row.credit))), cents(closing), follows(opening, rows, signOf(account), ['debit', 'credit'])],
    own(record, { account, from, to }) { const row = own.trial(record, from, to)[account] ?? { opening: 0, moved: 0, balance: 0 }; const sign = signOf(account); return [sign * row.opening, Math.abs(row.moved), sign * row.balance, true]; },
  },
  person: {
    read: (store, { account, name, from, to }) => books.ledger(store, { account, party: name, from, to }), shape: ({ opening, rows, closing }, { account }) => [cents(opening), cents(closing), follows(opening, rows, signOf(account), ['debit', 'credit'])], own: (record, { account, who, from, to }) => [signOf(account) * record.personAt(account, who, plus(from, -1)), signOf(account) * record.personAt(account, who, to), true],
  },
  vat: {
    read: (store, { from, to }) => books.vatSummary(store, { from, to }), shape: (row) => ({ ...money(row, ['outputVat', 'inputVat', 'difference', 'income']), registered: row.registered, parts: [row.output, row.input].map((rows) => sum(rows, (one) => cents(one.amount))) }),
    own(record, { from, to }) {
      const moved = record.balances({ from, to });
      const [outputVat, inputVat] = [0 - (moved['2210'] ?? 0), moved['1310'] ?? 0];
      const rates = record.taxes.filter((tax, i) => tax.from <= to && !(record.taxes[i + 1]?.from <= from)).map((tax) => tax.vat > 0);
      return { outputVat, inputVat, difference: outputVat - inputVat, income: own.income(record, from, to).income, registered: rates.every(Boolean) ? 'Yes' : rates.some(Boolean) ? 'Part' : 'No', parts: [outputVat, inputVat] };
    },
  },
  journal: {
    read: (store, { from, to }) => books.journalList(store, { from, to }), shape: ({ rows, total }) => ({ entries: rows.length, sum: sum(rows, (row) => cents(row.total)), total: cents(total), lines: ['Debit', 'Credit'].map((side) => sum(rows.flatMap((row) => row.lines), (line) => cents(line[side]))) }),
    own(record, { from, to }) { const mine = record.entries.filter(([day]) => day >= from && day <= to); const total = sum(mine, ([, amount]) => amount); return { entries: mine.length, sum: total, total, lines: [total, total] }; },
  },
  vouchers: { read: (store, { from, to }) => books.voucherList(store, { from, to }), ...papers('voucher', (one) => one.amount) },
  deposits: { read: (store, { from, to }) => books.depositList(store, { from, to }), ...papers('deposit', (one) => one.amount) },
  months: {
    read: (store) => books.months(store), shape: ({ rows, wrongDates }) => ({ rows: by(rows, (row) => row.period, (row) => [row.closed, row.entries]), wrong: wrongDates.length }),
    own(record) { const used = Map.groupBy(record.entries, ([day]) => monthOf(day)); return { rows: Object.fromEntries([...new Set([...used.keys(), ...record.closed])].sort().map((period) => [period, [record.closed.has(period), used.get(period)?.length ?? 0]])), wrong: 0 }; },
  },
  daysLeft: { read: (store, { from, to }, ctx) => daysLeft(store, { from, to }, ctx), shape: (rows) => by(rows, (row) => row.date, (row) => [row.closed, [...row.parts], cents(row.total)]), own: (record, { from, to }) => own.daysToPost(record, from, to) },
};

export const ANSWERS = { ...customers, ...tills, ...goods, ...suppliers, ...desk };
