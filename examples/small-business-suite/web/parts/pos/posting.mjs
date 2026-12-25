// Posts the till's day to the books: what was sold, the VAT in it, the discounts, how it was paid, what customers owe, and what the goods cost.
import { CODES, MEANS } from '../books/chart.mjs';
import { ZERO, between, byId, dec, fail, has, isDay, listAll, namedBy, orZero, sumOf } from '../inventory/commands/common.mjs';
import { Entry, POSTS_TO, People, postDifference } from '../inventory/posting.mjs';
import { STATUTORY, discountOf } from './commands/pricing.mjs';
import { drawerFigures } from './reports/shift.mjs';
import { isMoneyBack } from './commands/money.mjs';

const nameOf = (customer) => customer.Company || [customer.LastName, customer.FirstName].filter(Boolean).join(', ');

/** Sales are posted before the discount, which has its own account, so the books show what was given away. */
function postLine(entry, line) {
  const net = dec(line.VatableSales).add(line.ExemptSales);
  const vat = dec(line.VatAmount);
  const isVatInPrice = line.PriceIncludesVat && !line.RemovesVat;
  const discount = isVatInPrice ? discountOf(line).div(dec(1).add(line.VatRate)).round(2) : discountOf(line);
  entry.add(line.ReturnOf ? POSTS_TO.salesReturns : POSTS_TO.sales, net.add(discount).neg());
  entry.add(STATUTORY.includes(line.DiscountKind) ? POSTS_TO.statutoryDiscount : POSTS_TO.otherDiscount, discount);
  entry.add(POSTS_TO.outputVat, vat.neg());
}

/** Goods on the shelf become cost of sales, also for a voided sale: its stock came back in another movement of the same day. */
function postCost(entry, { StockValue, CostFix }) {
  const change = orZero(StockValue).add(orZero(CostFix));
  entry.add(POSTS_TO.inventory, change).add(POSTS_TO.costOfSales, change.neg());
}

function postPayment(entry, payment, sale, party) {
  const amount = isMoneyBack(payment) ? dec(payment.Amount).neg() : dec(payment.Amount);
  if (payment.MethodKind === 'OnCredit') entry.add(POSTS_TO.receivable, amount, party);
  else if (payment.MethodKind === 'ToRoom') entry.add(CODES.guestLedger, amount, party);
  else entry.add(MEANS[payment.MethodKind], amount);
  if (payment.Kind === 'Deposit') entry.add(POSTS_TO.customerDeposits, amount.neg(), party);
  else if (isMoneyBack(payment) && sale.Kind !== 'Return') entry.add(POSTS_TO.customerDeposits, amount.neg(), party);
  else if (payment.Kind === 'Payment' && payment.Seq > orZero(sale.Tenders).toNumber()) entry.add(POSTS_TO.receivable, amount.neg(), party);
}

/** The front desk posts the drawer of a shift that also took money for rooms. */
async function postOverShort(entry, store, shift) {
  const { payments, expected } = await drawerFigures(store, shift);
  const isTillOnly = payments.length > 0 && payments.every((p) => p.Sale && !p.Booking);
  if (has(store, 'booking') && !isTillOnly) return;
  const over = dec(shift.CountedCash).sub(expected.cash);
  entry.add(MEANS.Cash, over).add(POSTS_TO.overShort, over.neg());
}

/** What the books should show for the day, from the sales, payments and closed shifts as they are now. */
export async function dayEntry(store, date) {
  const day = { from: date, to: date };
  const [sales, lines, payments, moves, shifts] = await Promise.all([
    between(store, 'sale', day), between(store, 'saleLine', day), between(store, 'payment', day), between(store, 'stockMove', day, { Kind: 'SaleVoid' }),
    listAll(store, 'shift', { where: { BusinessDate: date }, state: 'Closed' }),
  ]);
  const paid = payments.filter((p) => p.Sale && p.state === 'Posted');
  const known = byId(sales);
  // A payment of today can be for a sale of an earlier or a later day, and its customer is needed too, also when it was voided.
  const others = await namedBy(store, 'sale', payments.map((p) => p.Sale).filter((id) => id && !known.has(id)));
  const people = new People(await namedBy(store, 'customer', [...sales, ...others.values()].map((sale) => sale.Customer)), nameOf, 'Customer');
  const partyOf = (sale) => (sale.Customer ? people.of(sale.Customer, `the customer of ${sale.Number ?? 'a sale'}`) : '');
  const entry = new Entry(people);
  for (const line of lines) {
    if (known.get(line.Sale)?.state !== 'Voided') postLine(entry, line);
    postCost(entry, line);
  }
  for (const move of moves) postCost(entry, move);
  for (const payment of paid) {
    const sale = known.get(payment.Sale) ?? others.get(payment.Sale) ?? fail(`The sale of payment ${payment.Number} was not found. This day cannot be posted.`, 'date');
    postPayment(entry, payment, sale, partyOf(sale));
  }
  for (const sale of sales.filter((row) => row.Kind === 'Layaway' && ['Completed', 'Returned'].includes(row.state))) {
    const deposits = await listAll(store, 'payment', { where: { Sale: sale.id, Kind: 'Deposit' }, state: 'Posted' });
    entry.add(POSTS_TO.customerDeposits, deposits.length > 0 ? sumOf(deposits, 'Amount') : ZERO, partyOf(sale));
  }
  for (const shift of shifts) await postOverShort(entry, store, shift);
  return entry;
}

/** { date }. Can be run again at any time: it posts only what is not there yet. */
export async function postDay(store, { date, look }, ctx) {
  if (!isDay(date)) fail('Choose the day.', 'date');
  return postDifference(store, ctx, { origin: 'Till', date, wanted: await dayEntry(store, date), what: 'Sales at the till', look });
}
