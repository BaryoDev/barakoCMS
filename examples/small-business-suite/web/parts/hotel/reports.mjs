// The hotel's reports. Each reads the store and gives back plain data: async (store, options, ctx) => result.
export { calendar, bill, arrivals, departures, inHouse, housekeeping } from './reports/stays.mjs';
export { dayReport } from './reports/day.mjs';
export { shiftReport } from './reports/shift.mjs';
export { roomRevenue, salesByKind, discountRegister, guestLedger, agentCommission, bookingsBySource, voidRegister } from './reports/sales.mjs';
