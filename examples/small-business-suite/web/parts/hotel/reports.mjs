// The hotel's reports. Each reads the store and gives back plain data: async (store, options, ctx) => result.
export { balances, calendar, bill, arrivals, departures, inHouse, housekeeping } from './reports/stays.mjs';
export { dayReport } from './reports/day.mjs';
export { shiftReport } from './reports/shift.mjs';
export { roomRevenue, salesByKind, discountRegister, agentCommission, bookingsBySource, voidRegister } from './reports/sales.mjs';
export { guestLedger } from './reports/ledger.mjs';
export { pastBookings, salesByBooking } from './reports/bookings.mjs';
export { customerAccounts, customerStatement } from './reports/accounts.mjs';
export { registrationCard, eventContract } from './reports/papers.mjs';
export { activityLog, multiShiftSummary } from './reports/activity.mjs';
export { LATE_DAYS, openBookings } from './reports/many.mjs';
export { keepsOldRates } from './reports/rates.mjs';
