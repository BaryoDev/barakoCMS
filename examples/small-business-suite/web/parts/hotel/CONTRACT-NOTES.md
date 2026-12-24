# Notes on the hotel contract

Exact shapes and small additions. Every row a report returns has the entry's fields at the top plus `id` and `state`.

## Commands

- `result` always has `id` (the main entry) and `warnings` (texts, often empty). `book` gives `{ id, booking, customer, nights, total, choice, warnings }`; numbers are given by the store when it saves, so read them after.
- A discount may be one object or a list. With a promo and a senior or PWD claim together, each line takes the lower of the two and `result.choice` is
  `{ won: 'Senior'|'Promo'|'Mixed', total, amounts: [{ kind, total }], lines: [{ description, night, won, amounts }] }`, otherwise null.
- `amountOff` and `percentOff` are per charge, not for the whole bill.
- `method` is the id of a `payMethod`. Its name or kind also works.
- `book` adds optional `eventName`. `addCharge` adds optional `room`, `approvedBy`, and `guests` for a package (extra heads become a second line). A late check-out without a price takes it from the business settings.
- `splitBill` and `transferCharge` are the same command; `lines: [ids]` moves several. A night still to come cannot be moved to another bill.
- `checkOut` also refuses while a deposit is still held, with the same `balanceNote` way out.
- `takePayment` refuses more than the balance: the rest is a deposit. `useDeposit` and `returnDeposit` take all that is left when no amount is given. `refundPayment` takes an optional `method`.
- A booking is never edited. `Departure` on the entry is what was first booked; the reports work out the real one from the nights held.
- `postDay` with nothing new gives `steps: []` and `result.posted` false. `run()` refuses an empty batch, so check `steps.length` first.
- A corrected line keeps the VAT and service rates of the line it corrects. A reversal has the same line's fields with quantity below zero, and its id is worked out from that line's id, so a line can be reversed only once.
- Leaving after midnight while the earlier day's shift is still open counts that night as slept. Arriving and leaving on one day keeps one night.

## Reports

- `calendar`: `{ from, to, rooms: [{ id, code, type, floor, state, note }], bars: [{ booking, number, room, from, to, guest, status, balance }], blocks: [{ room, from, to, note }], capped }`. `to` is the day they leave.
- `bill`: `lines` and `payments` hold only what counts. Voided ones are in `voided: { lines, payments }`. A line has `isReversal`, `isReversed`, `canChange`; a payment has `refunded`, `left`, `canVoid`.
  `booking` has the real `Arrival` and `Departure`, `BookedDeparture`, `nights` and `rooms` (codes). `totals` adds `gross`, `lessVat`, `refunded`.
- `dayReport`: `{ date, shift, shifts, openingCash, cashIn, cashOut, expectedCash, countedCash, overShort, byMeans: [{ means, received, paidOut, net, count }], byKind: [{ kind, amount, count }], refunds,
  deposits: { taken, used, returned }, chargesByKind: [{ kind, count, gross, statutoryDiscount, otherDiscount, vat, serviceCharge, total }], vat: { vatable, vat, exempt, lessVat, statutoryDiscount, serviceCharge, total },
  rooms: { total, blocked, occupied, occupancy, nightsSold, revenue, averageRate }, arrivals, departures, inHouse, payments, capped }`. `countedCash` and `overShort` are null while a shift is open.
- `shiftReport(store, { shift })`: the same money part for one shift, plus `opening`, `cheques: [{ number, bank, amount }]`, `counted`, `differences`, `saved` (what was stored when it closed).
- `arrivals`, `departures`, `inHouse` `(store, { date })`: `{ date, rows: [{ ...booking, rooms, nights, balance, overdue }], capped }`. `housekeeping`: `rows: [{ id, code, type, floor, state, note, guest, leaving, arriving, staying }]`.
- `roomRevenue(store, { from, to })`: `{ nightsSold, revenue, netRevenue, occupancy, averageRate, byRoom: [], byType: [] }`. `revenue` includes VAT and leaves out service charge; occupancy is a share, 0.75 for 75 percent.
- `salesByKind`, `discountRegister`, `voidRegister`, `agentCommission`, `bookingsBySource` `(store, { from, to })` and `guestLedger(store, { date })`: `{ rows, total or totals, capped }`.
