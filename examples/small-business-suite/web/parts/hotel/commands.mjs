// The hotel's commands. Each reads what it needs, checks it, and gives back one batch: (store, input, ctx) => { steps, key, result }.
import * as booking from './commands/booking.mjs';
import * as stay from './commands/stay.mjs';
import { moveStay as moveDates } from './commands/move-stay.mjs';
import * as changes from './commands/changes.mjs';
import * as charges from './commands/charges.mjs';
import * as payments from './commands/payments.mjs';
import * as shifts from './commands/shifts.mjs';
import * as posting from './commands/posting.mjs';
import { onBill } from './commands/save.mjs';
import { onDrawer } from '../shared/turns.mjs';

export const book = onBill(booking.book);
export const [checkIn, checkOut, cancelBooking, markNoShow, reopenBooking, extendStay, shortenStay, moveRoom] = [
  stay.checkIn, stay.checkOut, stay.cancelBooking, stay.markNoShow, stay.reopenBooking, stay.extendStay, stay.shortenStay, stay.moveRoom,
].map(onBill);
export const moveStay = onBill(moveDates);
export const [addRoom, removeRoom, setBreakfast, changeRate, setExtras] = [
  changes.addRoom, changes.removeRoom, changes.setBreakfast, changes.changeRate, changes.setExtras,
].map(onBill);
export const [addCharge, voidCharge, correctCharge, applyDiscount, transferCharge] = [
  charges.addCharge, charges.voidCharge, charges.correctCharge, charges.applyDiscount, charges.transferCharge,
].map(onBill);
export const splitBill = transferCharge;
export const [takePayment, collectAccount, takeDeposit, useDeposit, returnDeposit, refundPayment, voidPayment, closeShift] = [
  payments.takePayment, payments.collectAccount, payments.takeDeposit, payments.useDeposit, payments.returnDeposit, payments.refundPayment, payments.voidPayment, shifts.closeShift,
].map(onBill);
export { tooBig } from './commands/booking.mjs';
export { mergeCustomers } from './commands/customers.mjs';
export { openShift } from './commands/shifts.mjs';
export { setRoomState, blockRoom, unblockRoom } from './commands/rooms.mjs';
export const postDay = onDrawer(posting.postDay);
export { betterDiscount } from './commands/discounts.mjs';
