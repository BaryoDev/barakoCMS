// The hotel's commands. Each reads what it needs, checks it, and gives back one batch: (store, input, ctx) => { steps, key, result }.
export { book } from './commands/booking.mjs';
export { checkIn, checkOut, cancelBooking, markNoShow, reopenBooking, extendStay, shortenStay, moveRoom } from './commands/stay.mjs';
export { addRoom, removeRoom, setBreakfast, changeRate, setExtras } from './commands/changes.mjs';
export { addCharge, voidCharge, correctCharge, applyDiscount, splitBill, transferCharge } from './commands/charges.mjs';
export { takePayment, collectAccount, takeDeposit, useDeposit, returnDeposit, refundPayment, voidPayment } from './commands/payments.mjs';
export { mergeCustomers } from './commands/customers.mjs';
export { openShift, closeShift } from './commands/shifts.mjs';
export { setRoomState, blockRoom, unblockRoom } from './commands/rooms.mjs';
export { postDay } from './commands/posting.mjs';
export { betterDiscount } from './commands/discounts.mjs';
