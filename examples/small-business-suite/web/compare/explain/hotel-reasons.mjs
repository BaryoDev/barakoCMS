// Why the suite gives another figure than the earlier method at the front desk. `right` says which of the two to trust;
// `ask` is for the owner or the accountant to settle. Causes that add up share one id, such as "vatOut+lawCovers", which has the text of each.
import { CAUSES, setsOfCauses } from './hotel-causes.mjs';

const suite = (text) => ({ text, right: 'suite' });
const ask = (text) => ({ text, right: 'ask' });

const ONE_CAUSE = {
  // Discounts
  better: suite('A discount by law and a promo are never added together or blocked by the one given first: the guest gets the better of the two.'),
  lawExtras: ask('The discount of a senior or PWD also covers their extra bed and extra breakfast, not only the price of the room.'),
  lawCovers: ask('The discount of a senior or PWD is given on rooms, meals and items, and not on packages, halls and other charges agreed for a group.'),
  vatOut: suite('The share of a senior or PWD is free of VAT, so the VAT comes out first and the 20 percent is taken from what is left.'),
  vatOfSenior: suite('What a senior or PWD pays holds no VAT, and the VAT of every other charge is taken from its price after the discount.'),
  noGuests: suite('A booking has at least one guest, so the discount of a senior or PWD can always be worked out.'),
  tooManySeniors: suite('There cannot be more seniors than guests, so the discount is refused until the number of guests is put right.'),
  seniorAtOnce: suite('The discount of a senior or PWD is worked out as soon as it is given, also on a booking just made.'),
  perCharge: suite('Each charge is discounted and rounded to the centavo by itself, so the charges shown always add up to the total.'),
  discountOnce: suite('A discount is taken off once, also on a booking just made.'),
  discountKind: suite('A discount takes off what its kind says, a percent or an amount or both, and leaves out a figure that belongs to another kind.'),
  notOnDeduction: suite('A discount is taken from what is charged. A deduction already lowers the bill, so it is not made smaller by the discount.'),
  floor: suite('A discount can bring a charge down to zero and no lower.'),
  lastDiscount: suite('A new discount takes the place of the one before it. Discounts are not taken one on top of the other.'),
  amountPerCharge: ask('An amount off is taken once from the whole charge, not from each piece.'),
  roundedOnce: suite('The discount is worked out on the whole charge and rounded once, not on each piece.'),
  rounding: suite('Half a centavo or more goes up. The extra digits are not cut off.'),
  // Prices
  twoDecimals: suite('A price can have two decimals at most, so one with more is refused.'),
  qtyAboveZero: suite('A charge has a quantity above zero, so a line of nothing is refused and has no total.'),
  // Balance and leaving
  afterDiscounts: suite('The bill has one balance on every screen, after all discounts.'),
  wholeBill: suite('The bill has one balance on every screen: every charge counts, the restaurant included, and every discount is taken off.'),
  settleRule: suite('A guest can leave when the bill comes to nothing after every discount. Money paid too much or a deposit still held is given back first.'),
  // Payments
  perBill: ask('A payment goes against the whole bill and is not divided over rooms, items, halls and packages, so there is no such figure.'),
  noMoreThanBill: suite('No more than what is owed is taken. Cash above it is given back as change, and any other extra can be taken as a deposit.'),
  changeOfTotal: suite('Change is the cash given less what is owed on all the charges together, deductions included.'),
  depositOnce: suite('What was already given back counts, so a deposit cannot be returned twice.'),
  depositEnough: suite('No more of a deposit can be used than what is left of it, so what remains does not go below zero.'),
  refundIsNotDeposit: suite('Giving back a payment does not touch the deposit: the two are kept apart.'),
  onlyWhatIsOnAccount: suite('No more is taken on account than the guest owes there, so the balance does not go past zero.'),
  creditSales: suite('The statement lists what was charged to the account. A payment from a deposit is not credit.'),
  openToo: suite('A payment counts from the moment it is made, also when the booking is not closed yet.'),
  rowsOneByOne: suite('Every entry is listed by itself, also when two have the same time, amount and reference.'),
  nothingIsNoEntry: suite('An amount of nothing is not recorded, so it has no line of its own.'),
  // Papers
  cardExtras: suite('The total on the card counts the extra beds.'),
  cardOnePrice: suite('The card shows one price only when every night costs the same.'),
  contractWhole: suite('The contract shows the whole bill with every charge and every payment, guest rooms and items included.'),
  paymentsOneByOne: suite('Every payment is listed by itself, also when two have the same reference number or none.'),
  // Shifts
  equalRows: suite('Two payments that look the same are two payments, so both count.'),
  afterMidnight: suite('What is paid after midnight, or for a night after the report was printed, still belongs to the shift that took it.'),
  removedToo: suite('Money that was taken counts, also when the charge it was for was removed later.'),
  vatApart: suite('The discount is the 20 percent alone. The VAT left out for a senior or PWD is shown apart from it.'),
  discountByNight: suite('A discount counts on the day of the night it was given for, and not in the shift that was paid for it.'),
  countNotMoney: suite('A difference found when the drawer is counted is not money received, so it is not added to the cash.'),
  accountsToo: suite('Cash that guests pay on their account is cash received, so it counts too.'),
  cashApart: suite('Cash is compared with cash. Cards and cheques each have their own expected and counted amount, so they cannot hide a shortage.'),
  chequeAmount: suite('The amount of the cheques is saved, not how many there were.'),
  salesByDay: suite('The sales of a day are the charges that belong to that day, paid or not.'),
  oncePerNight: suite('A discount is counted once for the night it was given for, and not again with each payment for that night.'),
  countedAgain: suite('Over or short is worked out again from the cash that was counted and the cash that came in, without cards and cheques.'),
  noShift: suite('There is no shift in this range, so there is nothing to add up.'),
  // Books
  cashReceived: suite('The entry shows the cash that came in and went out, not the whole count with the cash the drawer started with.'),
  slipsReceived: suite('Cards and cheques are entered at the amounts received, not at the count of the shift or the number of cheques.'),
  creditOfDay: suite('Every charge to an account is entered on the day it was made.'),
  promoInPrice: ask('A promo is already off the price when income is entered, so it has no line of its own in the entry. The discount report lists it.'),
  missingShift: suite('A shift number that was never used does not make the cash of the other shifts disappear.'),
  discountNotPaid: suite('What a guest still has to pay is not a discount, so only the discount itself is entered.'),
  incomeByCharge: suite('Income is entered once for each charge, on the day the charge belongs to. Payments and deposits are not income.'),
  vatByCharge: suite('VAT is entered from each charge. A deposit has none, and neither has the share of a senior or PWD.'),
  entryBalances: suite('Every charge, payment and deposit is entered with both its sides, so debits always equal credits.'),
  // Figures
  notTaken: suite('A figure like this cannot be entered, for example a price below zero or more than 100 percent off, so there is nothing to add up.'),
  // Periods
  revenueByNight: suite('A room earns on the night it is used, not on the day the guest leaves.'),
  unsettledToo: suite('A booking counts when the guest has left, whether it is fully paid or not.'),
  monthEnd: suite('The last day of a month is a day like any other, so a report up to that day has figures.'),
  vatOfSale: suite('The VAT of a booking is worked out from each of its charges after the discount, not copied from a figure saved with the bill.'),
  everyBooking: suite('A booking is listed also when nothing was paid yet or when it has no room.'),
  daysAreNights: suite('The number of days is the number of nights, and it does not grow with each payment.'),
  factsMissing: ask('The facts do not say what else was on the bill, what a discount was taken from or how many guests were seniors, so there is nothing to work this out from.'),
};

function combined(id) {
  const parts = id.split('+').map((one) => ONE_CAUSE[one]);
  return { text: parts.map((part) => part.text).join(' '), right: parts.some((part) => part.right === 'ask') ? 'ask' : 'suite' };
}

const groups = Object.values(CAUSES).flatMap((fields) => Object.values(fields).map(([faults]) => faults));

export const HOTEL_REASONS = { ...ONE_CAUSE, ...Object.fromEntries(setsOfCauses(groups).map((id) => [id, combined(id)])) };
