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
- `postDay` with nothing new gives `steps: []` and `result.posted` false. `run()` then answers `nothing: true`.
- A corrected line keeps the VAT and service rates of the line it corrects. A reversal has the same line's fields with quantity below zero, and its id is worked out from that line's id, so a line can be reversed only once.
- Leaving after midnight while the earlier day's shift is still open counts that night as slept. Arriving and leaving on one day keeps one night.
- `approvedBy` (id of a staff member whose position is Owner or Supervisor) is needed from a front desk user for: a refund, a deduction, a typed price below the list, a manual discount, voiding or lowering a charge, checking out with an
  amount open, and going over a credit limit. Without it the command fails on the field `approvedBy`. An owner or supervisor who is signed in approves with their own name, and needs a staff entry with that position. Each of these saves an `auditNote` in the same batch with `ApprovedBy` and `Reason`, and the charge or refund keeps `ApprovedBy` too.
- Voiding a payment, opening a bill again and merging customers belong to the owner or a supervisor in the package itself, so `approvedBy` does not help there. They may void a payment they took themselves.
- The server checks by itself, whatever program sends it: `ApprovedBy` names an owner or supervisor for a refund, a deduction, a manual discount, a room charge without a night, and a price below the list for a room, extra bed, extra breakfast, item or package. A line below zero must take back a charge of the same bill, and no more than it. `BasedOn` on a line names the one it follows; the same price or a higher one than that needs nobody.
- A rule cannot tell: who really agreed (a clerk can name any supervisor), a charge voided or lowered in quantity, a typed price where the list has none, an extra bed or breakfast without its night, and a cheaper price chosen from the list. The commands ask for the first five; the last is allowed.
- One guest in a room: checking in writes a `roomUse` for each room, and the store holds one per room that is `In`. The booking's `RoomTaken` must name one. A program that writes only one `roomUse` for a booking of several rooms, or that ends somebody else's, is not stopped. A room that joins a stay on a later day is only guarded from the day somebody moves in with a command.
- `MadeOn` and `EndedOn` (nights and charges) and `History` (bookings) hold the business day of each change. `dayReport`, `arrivals`, `departures`, `inHouse` and `guestLedger` for a day that is over show it as it stood that day. The total number of rooms is today's.
- `Staying` on a booking is true from check-in to check-out, because the server's list cannot filter on a state.
- The credit limit counts stays and till sales on account together (`web/parts/shared/credit.mjs`), at the desk and at the till. A due date uses the customer's `DaysToPay`, then `CreditDays`, then 30.
- `addRoom({ booking, room, rate, breakfast, extraBeds, extraBreakfasts, price, from, to, discount, reason })`: without days it is for the rest of the stay. `removeRoom({ booking, room, nights, reason })`: without `nights`, all still to come.
- `setBreakfast`, `changeRate` and `setExtras({ booking, room, nights, extraBeds, extraBreakfasts })` change nights from today on; without `nights`, all of them. They give `{ change, balance, nights }`. A finished night is put right with `correctCharge`.
- Extra breakfasts are never more than extra beds. `correctCharge` with `change.guests` on a package changes its extra guests; voiding the package takes them along.
- `closeShift` needs a `note` when the cash is over or short.
- A payment with a method of kind `OnCredit` puts the bill on the customer's account. `collectAccount({ customer, booking, method, amount, tendered, reference })` receives it later, oldest stay first, and gives `{ payments, amount, change, left }`.
- `mergeCustomers({ keep, merge, take: [fields], reason })`: a batch cannot edit, so save `result.update` afterwards, when it is not null, with `store.update(update.id, update.data)`.

## Reports

- `calendar`: `{ from, to, rooms: [{ id, code, type, floor, state, note }], bars: [{ booking, number, room, from, to, guest, status, balance }], blocks: [{ room, from, to, note }], capped }`. `to` is the day they leave.
  With `balances: false` it needs about 15 requests and `balance` is null; `balances(store, { bookings: [ids], from, to })` gives `{ id: amount }` afterwards. Draw the bars first, then the amounts.
- `bill`: `lines` and `payments` hold only what counts. Voided ones are in `voided: { lines, payments }`. A line has `isReversal`, `isReversed`, `canChange`; a payment has `refunded`, `left`, `canVoid`.
  `booking` has the real `Arrival` and `Departure`, `BookedDeparture`, `nights` and `rooms` (codes). `totals` adds `gross`, `lessVat`, `refunded`.
- `dayReport`: `{ date, shift, shifts, openingCash, cashIn, cashOut, expectedCash, countedCash, overShort, byMeans: [{ means, received, paidOut, net, count }], byKind: [{ kind, amount, count }], refunds,
  deposits: { taken, used, returned }, chargesByKind: [{ kind, count, gross, statutoryDiscount, otherDiscount, vat, serviceCharge, total }], vat: { vatable, vat, exempt, lessVat, statutoryDiscount, serviceCharge, total },
  rooms: { total, blocked, occupied, occupancy, nightsSold, revenue, averageRate }, arrivals, departures, inHouse, payments, capped }`. `countedCash` and `overShort` are null while a shift is open.
- `shiftReport(store, { shift })`: the same money part for one shift, plus `opening`, `cheques: [{ number, bank, amount }]`, `counted`, `differences`, `saved` (what was stored when it closed).
- `arrivals`, `departures`, `inHouse` `(store, { date })`: `{ date, rows: [{ ...booking, rooms, nights, balance, overdue }], capped }`. `housekeeping`: `rows: [{ id, code, type, floor, state, note, guest, leaving, arriving, staying }]`.
- `roomRevenue(store, { from, to })`: `{ nightsSold, revenue, netRevenue, occupancy, averageRate, byRoom: [], byType: [] }`. `revenue` includes VAT and leaves out service charge; occupancy is a share, 0.75 for 75 percent.
- `salesByKind`, `discountRegister`, `voidRegister`, `agentCommission`, `bookingsBySource` `(store, { from, to })` and `guestLedger(store, { date })`: `{ rows, total or totals, capped }`.
- Cash and cheques taken out for suppliers, vouchers and the bank come off the expected money: `takenOut: [{ id, number, what, means, amount, note }]` and `takenOutCash`. The till uses the same sum, `web/parts/shared/drawer.mjs`.
- `pastBookings(store, { search, from, to, state, room, agent, limit })` (days are of arrival) and `salesByBooking(store, { from, to })` (days are of leaving): rows are bookings with `rooms, nights, gross, lessVat, statutoryDiscount, otherDiscount, discounts, vat,
  charges, paid, onCredit, refunds, depositHeld, balance`, and `totals`. `pastBookings` also gives `found`.
- `multiShiftSummary(store, { shifts: [ids] })`: `rows: [{ id, number, date, drawer, cashier, state, cash, card, cheque, eWallet, bank, onCredit, openingCash, takenOutCash, expectedCash, countedCash, overShort, deposits, refunds, onAccount }]`, `totals`.
- `activityLog(store, { from, to, staff, action, search })`: `rows: [{ id, at, date, name, action, subject, subjectId, detail, approvedBy }]`, `actions`.
- `customerAccounts(store, { date })`: `rows: [{ customer, name, phone, creditLimit, stays: [{ number, date, due, owed, age }], ...ages }]`. `customerStatement(store, { customer, from, to })`: `opening`, `rows: [{ date, what, number, charge, payment, amount, balance }]`, `closing`, `ages`.
  Both are about stays only; what is owed at the till is in its own report.
- `registrationCard(store, { booking }, ctx)`: `{ business, booking, customer, rooms: [{ code, type, from, to, nights, price, prices, extras, total }], total, idShown, houseRules }`. `price` is null when the nights differ.
- `eventContract(store, { booking }, ctx)`: `{ business, booking, customer, eventName, guests, packages, functionRooms, others, payments, totals, terms }`.
