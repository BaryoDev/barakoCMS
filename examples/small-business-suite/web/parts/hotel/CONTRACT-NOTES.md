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
- A booking is never edited. `Arrival` and `Departure` on the entry are what was first booked; the reports work out the real ones from the nights held. A night with `MovedTo` marks a stay that moved, so that lists by date find it.
- `postDay` with nothing new gives `steps: []` and `result.posted` false. `run()` then answers `nothing: true`.
- A corrected line keeps the VAT and service rates of the line it corrects. A reversal has the same line's fields with quantity below zero, and its id is worked out from that line's id, so a line can be reversed only once.
- Leaving after midnight while the earlier day's shift is still open counts that night as slept. Arriving and leaving on one day keeps one night.
- Approvals follow `web/parts/shared/APPROVAL.md`: give the command `approvedBy`, run it with `withApproval`, and the approver signs in when it is not the person at the desk. An owner or supervisor who is signed in approves
  by themselves and needs a staff entry linked to their sign-in. The approval is good for one save, on that bill, that day, up to the amount. The actions are `Bill`, `Refund`, `DepositReturn`, `CheckOut` and `CreditLimit`.
- What needs one, asked by the server itself: a refund or deposit given back; a deduction; any discount the law does not set, a promo or one without a kind included; a percentage above the tax setting; a price below the list for a
  room, extra bed, extra breakfast, item or package; a room charge without a night; taking a charge off or making it smaller; giving up a night that was slept; keeping the price of another room type after a move (`keepPrice`);
  checking out with an amount open (with `balanceNote`). The same goes for a stay on account over the credit limit. A move, a shorter stay, a no show and a cancelled booking need none for nights still to come; other charges
  that are taken off with them do.
- Tonight counts as used once the guest has checked in, also in the morning: leaving early, or giving up tonight's room, asks for an approval of the amount. Tomorrow and later do not. A move to another room tonight does not. There is no
  cut-off time: the calendar day in Manila decides.
- An approval covers what it was asked for: one thing at one price, for the quantity then. More of it, a second line based on it, or a longer stay at an agreed price asks again. A guest who stays longer keeps a price that was the list price
  when they came in (`AtList`, written by the server), also when the list went up since.
- A night has one room charge, of one whole night. A free night is a room charge of 0, with an approval, and is in `unusualPrices`. `checkOut` with a night that has no charge asks for `balanceNote` and an approval, as an open balance does.
  `postDay` gives such nights of its day in `result.warnings`, also when there is nothing to post.
- `cancelBooking` and `markNoShow` are refused while money is owed, which can only be a sale from the till or a charge that stays.
- An `OnCredit` payment for a customer without a `CreditLimit` needs an approval each time.
- With `guests` and a `qty` above 1, every package brings its own included guests.
- New fields, all written by the commands: on a charge `Key`, `TaxSetting`, `Replaces` (the charge it takes the place of), `TakesBack`, `Approval`, `TakenOff`, `VoidApproval`, `VoidTakenOff`; on a night `RateFrom`, `Approval`,
  `ReleaseApproval`; on a booking `Approval`. A charge is taken back once and never after it was voided. No charge, night or price changes on a booking that is checked out.
- Every command that changes a bill takes a turn on it (`web/parts/shared/RACES.md`). When somebody else was first, `run()` runs the command again by itself, so a screen shows only the last answer. A refusal by a rule for single values
  comes in plain words (`web/engine/taken.mjs`).
- Voiding a payment, opening a bill again and merging customers belong to the owner or a supervisor in the package itself, so `approvedBy` does not help there. They may void a payment they took themselves.
- A shift is opened by the person who works in it and closed by them, a supervisor or the owner.
- A rule cannot tell: that the tax setting named on a charge is the newest one; a cheaper price chosen from the list; a typed price where the list has none (other, restaurant, late check-out); an extra bed or breakfast without its
  night. The commands work out the first, and ask for approval of the last. The day report shows the prices (`unusualPrices`), and `docs/known-limits.md` tells the owner.
- A deduction has the VAT of what it is taken from. `addCharge` with kind `Deduction` takes `takenFrom`, the id of a charge on this bill. Without it the deduction is shared in proportion between the charges free of VAT and those
  with VAT, as the guest pays them. `ExemptBack` on the charge is the part free of VAT, below zero, and the store checks it. When the VAT of the charges changes later, for example by a senior card shown late, the command replaces the
  deduction too; one of a finished day is taken back today. A deduction moved to another bill keeps its share.
- A deduction has the tax setting and the rates of its charge, whatever is in force on its own day. One from the whole bill becomes one line for each tax setting on the bill, shared by what the charges came to. `voidCharge` on one of these
  lines leaves the others and says so in `warnings`.
- Checking in, checking out, cancelling, a no show and opening again need a turn on the booking, also from another program. Cancel and MarkNoShow need `Key`, the booking's own id.
- The server writes `UsualPrice` (the price in the default price list, or of the item or package, at that moment) and `EnteredBy` (the user id) on every charge, whatever the caller sends. A charge with a `MadeOn` more than a day ago is
  refused unless it belongs to a shift of that day that is still open.
- One guest in a room: checking in writes a `roomUse` for each room, and the store holds one per room that is `In`. The booking's `RoomTaken` must name one. A program that writes only one `roomUse` for a booking of several rooms, or that ends somebody else's, is not stopped. A room that joins a stay on a later day is only guarded from the day somebody moves in with a command.
- `MadeOn` and `EndedOn` (nights and charges) and `History` (bookings) hold the business day of each change. `dayReport`, `arrivals`, `departures`, `inHouse` and `guestLedger` for a day that is over show it as it stood that day. The total number of rooms is today's.
- `Staying` on a booking is true from check-in to check-out, because the server's list cannot filter on a state.
- The credit limit counts stays and till sales on account together (`web/parts/shared/credit.mjs`), at the desk and at the till. A due date uses the customer's `DaysToPay`, then `CreditDays`, then 30.
- `addRoom({ booking, room, rate, breakfast, extraBeds, extraBreakfasts, price, from, to, discount, reason })`: without days it is for the rest of the stay. `removeRoom({ booking, room, nights, reason })`: without `nights`, all still to come. A room whose nights are over gives its key back this way while the guests in the other rooms stay (`nightsReleased` 0).
- `setBreakfast`, `changeRate` and `setExtras({ booking, room, nights, extraBeds, extraBreakfasts })` change nights from today on; without `nights`, all of them. They give `{ change, balance, nights }`. A finished night is put right with `correctCharge`.
- Extra breakfasts are never more than extra beds. `correctCharge` with `change.guests` on a package changes its extra guests; voiding the package takes them along.
- A deduction that names its charge (`takenFrom`) goes where the charge goes. `voidCharge` and giving up a night take it off too, `transferCharge` moves it along (which then asks for an approval). `warnings` says so, and names the
  deductions of the whole bill that stay. `transferCharge` leaves a note "Charge moved" on both bills.
- `addCharge` with `kind: 'LateCheckOut'` and no price uses the house rule for all rooms of the last night, or for one with `room`. The time limit counts from the day the room is given back. A last night that was free does not make the late hours free: the price is that of the last night of the room that had one, and without any the clerk writes it.
- `refundPayment` and `returnDeposit` give a warning when more cash goes out of the drawer than it holds by the entries. They never refuse it.
- `closeShift` needs a `note` when the cash, the card slips, the cheques or the transfers are over or short. `OverShort` and the books are about cash only. `result.differences` is `{ cash, card, cheque, other }`, null for what was not counted.
- `moveStay({ booking, arrival, departure, room, rate, keepPrice, reason, approvedBy })` gives a stay other dates before check-in. Without `departure` it keeps its number of nights, without `room` all rooms move. Nights are given up and taken in one step, deposits stay on
  the bill, and nights at the list price take the list as it is now unless `keepPrice` is true. An agreed price asks for its approval again. `{ arrival, departure, nights, change, balance, warnings }`.
- `extendStay` and `shortenStay` take `rooms: [ids]` for some of the rooms. `addCharge` takes `date`, a later day of the stay. `book` and `addRoom` keep `eventName` on the nights of a function room.
- `applyDiscount` replaces a discount that is there. `result.replaced: [{ kind, percentOff, amountOff, charges, off }]` says which, for the window.
- A cheque number is the reference of a cheque, also for a method with `NeedsReference`. An agent goes with any `source`.
- A payment with a method of kind `OnCredit` puts the bill on the customer's account. `collectAccount({ customer, booking, method, amount, tendered, reference })` receives it later, oldest stay first, and gives `{ payments, amount, change, left }`.
- `mergeCustomers({ keep, merge, take: [fields], reason })`: a batch cannot edit, so save `result.update` afterwards, when it is not null, with `store.update(update.id, update.data)`.

## Reports

- `calendar`: `{ from, to, rooms: [{ id, code, type, floor, state, note }], bars: [{ booking, number, room, from, to, guest, status, balance }], blocks: [{ room, from, to, note }] }`. `to` is the day they leave.
  With `balances: false` it needs about 15 requests and `balance` is null; `balances(store, { bookings: [ids], from, to })` gives `{ id: amount }` afterwards. Draw the bars first, then the amounts.
- `bill`: `lines` and `payments` hold only what counts. Voided ones are in `voided: { lines, payments }`. A line has `isReversal`, `isReversed`, `canChange`; a payment has `refunded`, `left`, `canVoid`.
  `booking` has the real `Arrival` and `Departure`, `BookedDeparture`, `nights` and `rooms` (codes). `totals` adds `gross`, `lessVat`, `refunded`.
- `bill` also has `uncharged: [{ id, night, room }]`, the nights held that nobody charged, for a booking that is still open.
- `dayReport`: `{ date, shift, shifts, openingCash, cashIn, cashOut, expectedCash, countedCash, overShort, byMeans: [{ means, received, paidOut, net, count }], byKind: [{ kind, amount, count }], refunds,
  deposits: { taken, used, returned }, chargesByKind: [{ kind, count, gross, statutoryDiscount, otherDiscount, vat, serviceCharge, total }], vat: { vatable, vat, exempt, lessVat, statutoryDiscount, serviceCharge, total },
  rooms: { total, blocked, occupied, occupancy, nightsSold, revenue, averageRate }, arrivals, departures, inHouse, payments, unusualPrices }`. `unusualPrices` is `{ typed, cheaper, cheaperTotal, uncharged: [{ id, Booking, number, guest, room, night }] }` with rows
  `{ id, Booking, number, guest, kind, description, first, count, qty, price, usual, amount, below, by, approvedBy, at }` for charges written on that day, always of the whole day. `countedCash` and `overShort` are null while a shift is open.
- `shiftReport(store, { shift })`: the same money part for one shift, plus `opening`, `cheques: [{ number, bank, amount }]`, `counted`, `differences`, `differenceWords` (a sentence, empty when all agrees), `saved` (what was stored when it closed). `payments` holds used deposits and amounts put on account too, which are no money of the shift: `isMoney` in `screens/money-report.mjs`.
- Each of `dayReport().shifts` and of the rows of `multiShiftSummary` has `expected`, `counted` and `differences` by `cash`, `card`, `cheque`, `other`.
- `arrivals`, `departures`, `inHouse` `(store, { date })`: `{ date, rows: [{ ...booking, rooms, nights, balance, overdue }] }`. `housekeeping`: `rows: [{ id, code, type, floor, state, note, guest, leaving, arriving, staying, stayClean }]`. `stayClean` is a room to clean although its state is clean: the guest slept there, stays on, and nobody marked the room today.
- Rows of `inHouse` and `departures` have `breakfastRooms`, `extraBreakfasts` and `breakfasts`, the people who eat that morning; null when only some rooms have breakfast, because nobody wrote who sleeps where. A bill line from the till has `saleNumber`, `postedBy` and `approvedBy`.
- `roomRevenue(store, { from, to })`: `{ nightsSold, revenue, netRevenue, occupancy, averageRate, extras, toCome: { nights, revenue }, functions: { days, revenue }, byRoom: [], byType: [] }`. Nights to come are in the figures, and `toCome` says how much of them. Function rooms are only in `functions`. `revenue` includes VAT and leaves out service charge, and so does `extras`: extra beds, extra breakfasts and late check-outs. One that belongs to no single room is in a last row, `id: 'none'`; occupancy is a share, 0.75 for 75 percent.
- `salesByKind`, `discountRegister`, `voidRegister`, `agentCommission`, `bookingsBySource` `(store, { from, to })` and `guestLedger(store, { date })`: `{ rows, total or totals }`.
- What an agent gets is a percent of the whole bill after discounts, extras included, and a fixed amount for each booking.
- `vatable` and `exempt` of some days can be below zero: something was taken off, or taken back, on these days from a sale that stands on another day. No sale does that by itself.
- A charge that took the place of an approved one keeps its approver in `unusualPrices` and `discountRegister`, although nobody was asked again.
- The cash of a whole day in `dayReport`: `openingCash` is the first opening of each drawer, and `expectedCash` is that plus cash in, less cash out, less `takenOutCash`, less `takenBetween`, plus `addedBetween`. A shift that opens a drawer
  after another shift closed it took the cash over: `handedOver` is that cash, and `handovers: [{ drawer, from, to, counted, opened, change }]` shows each one. `takenBetween` and `addedBetween` are the differences between what was counted and
  what the next shift opened with. `countedCash` is the last count of each drawer. For one shift by itself all of these are zero.
- Cash and cheques taken out for suppliers, vouchers and the bank come off the expected money: `takenOut: [{ id, number, what, means, amount, note }]` and `takenOutCash`. The till uses the same sum, `web/parts/shared/drawer.mjs`.
- `pastBookings(store, { search, from, to, state, room, agent, limit })` (days are of arrival) and `salesByBooking(store, { from, to })` (days are of leaving): rows are bookings with `rooms, nights, gross, lessVat, statutoryDiscount, otherDiscount, discounts, vat,
  charges, received, refunds, paid, onCredit, depositHeld, balance`, and `totals`. `paid` is `received` less `refunds`, as on the bill. `pastBookings` also gives `found` and takes `customer`, with the bookings of entries merged into it.
- `multiShiftSummary(store, { shifts: [ids] })`: `rows: [{ id, number, date, drawer, cashier, state, cash, card, cheque, eWallet, bank, onCredit, openingCash, takenOutCash, expectedCash, countedCash, overShort, deposits, refunds, onAccount }]`, `totals` (not of opening, expected and counted cash, because a handover would be in them twice).
- `saysVat` on `bill`, `dayReport`, `salesByKind`, `salesByBooking`, `discountRegister` and `roomRevenue`: false for days on which the business was not registered for VAT. A screen or a paper then shows no VAT at all, not even zero.
  `vatable` holds only charges with a rate. Those without one are in `outsideVat`, which is worth a row only when `saysVat` is true, for a business that registered in between.
- `activityLog(store, { from, to, staff, action, search })`: `rows: [{ id, at, date, name, action, subject, subjectId, detail, approvedBy }]`, `actions`.
- `customerAccounts(store, { date })`: `rows: [{ customer, name, phone, creditLimit, stays: [{ number, date, due, owed, age }], ...ages }]`. `customerStatement(store, { customer, from, to })`: `opening`, `rows: [{ date, what, number, charge, payment, amount, balance }]`, `closing`, `ages`.
  Both are about stays only; what is owed at the till is in its own report.
- `registrationCard(store, { booking }, ctx)`: `{ business, booking, customer, rooms: [{ code, type, from, to, nights, price, prices, extras, discount, total }], discount, total, idShown, houseRules }`. Nights at their price, plus extras, less `discount` is the total.
- After two customers are merged, `customer` and `booking.Phone` in `bill` and on every paper are those of the entry that was kept. `price` is null when the nights differ.
- `eventContract(store, { booking }, ctx)`: `{ business, booking, customer, eventName, guests, packages, functionRooms, others, payments, totals, terms }`.
- `keepsOldRates(store, { setting })`: which guests who are here or still to come keep other rates than a tax setting has, because a price is agreed when it is booked. `setting` is the entry's fields, also while it is still being
  typed; without it the newest setting is taken. `{ from, rates: { serviceRate, vatRate, pricesIncludeVat }, rows: [{ ...booking, serviceRate, vatRate, pricesIncludeVat, charges, first, last, amount }] }`. `serviceRate` of a row
  is the one that is kept, as a share (0.1 for 10 percent); `charges` counts the charges from the first day of the setting on, `amount` is what they come to.

## Long lists

- No report gives a part of a list. `listAll` (`commands/common.mjs`) throws a `CommandError` with `cutOff: true` when there are more entries than it reads, also when a `limit` was given. `listSome` is for a list
  that says itself that it is not all of them, and for "the newest one": it has `total` and `capped`. Only `pastBookings` still gives `capped`, with `found`, because its page says that they are the newest 200. Its `totals` are null then.
- `ReportScreen` shows no figure of a report that was cut off, and says "Choose fewer days" only when more than one day was chosen.
- `guestLedger` and `customerAccounts` start from `openBills(store, date)` in `commands/bill-sums.mjs`: what every bill comes to at the end of a day, from the sums kept at the end of a month (`keptBalance`, `Of: 'guestLedger'`) and
  the entries dated between. Kept sums are used only while the store counts the same numbers of entries, and of voided ones, up to that day. Without any, everything is read, which is slower and gives the same. An entry must
  therefore never be deleted, and never change its `BusinessDate`, `Booking` or amount.
- `keepSums(store, ctx, date)` (`commands/posting.mjs`) keeps the months before a day. Call it after a posting was saved. It never throws.
- `guestLedger` also gives `books`: null for somebody who may not read the journal, `{ posted: false }` while the day is not wholly posted, else `{ posted: true, balance, difference }` against account 1110, which is worked out from the journal alone.
- A state cannot be asked for on the server. For the few that are still open use `stillIn` (`web/engine/still-in.mjs`). `openBookings(store, day)` gives the guests in house and the reservations that ended at most 60 days ago or are still to come;
  `forgotten` counts the older ones.
