// How the owner's earlier desktop programs worked an amount out, restated from their rules. Used only to explain differences: nothing in the
// suite charges a guest with these.
import { dec } from '../engine/decimal.mjs';

const D = dec;
const round = (x) => D(x).round(2);
const vatDivisor = (rate) => D(1).add(D(rate));
const total = (list) => list.reduce((sum, x) => sum.add(D(x)), D(0));

export const seniorPerRoom = ({ price }) => round(D(price).div(vatDivisor('0.12')).mul('0.8'));

export const seniorOffWholeBill = ({ total: bill, general = 0, seniors, guests, vat = '0.12', rate = '0.2' }) => {
  const base = D(bill).sub(D(general));
  const discount = round(base.div(vatDivisor(vat)).mul(D(seniors)).div(D(guests)).mul(D(rate)));
  return base.sub(discount);
};

export const percentOffShelfPrice = ({ price, qty = 1, rate = '0.2' }) => round(D(price).mul(D(1).sub(D(rate)))).mul(D(qty));

export const generalOffRoom = ({ price, percent = 0, amount = 0 }) => round(D(price).sub(D(price).mul(D(percent)).div(100)).sub(D(amount)));

export const vatInsideBill = ({ total: bill, vat = '0.12' }) => round(D(bill).sub(D(bill).div(vatDivisor(vat))));

export const depositReturned = ({ taken, used, timesPressed }) => D(taken).sub(D(used)).mul(D(timesPressed));

export const balanceIgnoringRefunds = ({ charges, paid }) => total(charges).sub(total(paid));

export const chequeTotalSaved = ({ cheques }) => D(cheques.length);

export const receiptsCountingEqualRowsOnce = ({ payments }) => total([...new Set(payments.map((p) => D(p).toFixed(2)))]);

export const receiptsDatedShiftDayOnly = ({ payments, day }) => total(payments.filter((p) => p.day === day).map((p) => p.amount));

export const accountingDebitsLessCredits = ({ openingCash, received, seniorOff, grossCredited }) =>
  D(openingCash).add(total(received)).add(D(seniorOff)).sub(D(grossCredited));

export const revenueOnDayOfLeaving = ({ nights, leaves, from, to }) => (leaves >= from && leaves <= to ? total(nights) : D(0));
