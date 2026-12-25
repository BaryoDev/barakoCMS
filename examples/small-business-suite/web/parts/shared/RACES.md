# Two people at once

Rules read other entries: a bill is settled when its charges and payments add up, a drawer when its payments do. Two saves that write different entries
do not see each other, so each can pass alone and be wrong together: a charge and a check-out, a payment and the close of its shift, a refund and the
void of the same payment.

## The turn

An entry of the type `turn` (`Bill`, `Shift`, `After`) makes them wait for each other. Its states are Asked, Held, Done and Dropped, and it is unique by
`Bill` and by `Shift` while it is Asked. Every save that changes a bill, a sale or a drawer does this in one batch:

1. create the turn, and 2. `Take` it. The store lets one save at a time do this for the same bill or shift; the next one waits up to 5 seconds.
3. its own steps. Their rules now read everything the save before it wrote, and they refuse when no turn is Held.
4. `Done`.

`After` is how many turns the command saw before it read the bill, in any state. When more were asked for since, `Take` is refused with "Somebody else changed this at the
same moment", because the amounts in the steps come from what was read. `run()` in `web/engine/run.mjs` then runs the command again, up to 6 times: it
reads the new state and fits in, or says why it cannot. The person sees no error unless there is a reason. Nothing is changed by an attempt that lost.

Without internet, or while something of this device still waits to be sent, `After` is left out: only the rules decide when it is sent.

Only somebody who may use a shift may ask for a turn on it: its cashier, a supervisor or the owner (`own-drawer`).

## A turn left behind

A save asks and takes in one batch, so an Asked turn that anybody can see was never taken: somebody wrote only the first step by hand. It would stop
every later save on that bill or drawer. When a save is refused because of it, `run()` and the sending of what waited on a device move it to Dropped
(`web/engine/left-turns.mjs`) and try again. Dropping changes no money and
no bill. Two people who find the same one still wait for each other, because the turns of both are counted.

A turn that was taken by hand and never ended is Held. It would let whoever left it save on that bill without waiting, so nobody else can take a turn there
(`nobody-left-one`) until it is cleared: `Clear`, Held to Dropped, which only the owner or a supervisor may do. When one of them saves, `left-turns.mjs` clears
it and sends the save again, with the same key, so nothing is kept twice. A clerk is told to ask one of them. The save that was left half done is not
known to anybody but its writer: look in the turn at who made it.

Two steps for asking and taking are needed: the rules of a step are checked before the store waits, so the count has to be in the step after it.

## In a command

- `inTurn(ctx, { bills, shifts }, steps, seen)` in `turns.mjs` puts the turns around the steps. Bills come first, then shifts, each sorted, so that two
  saves never hold what the other waits for.
- `onDrawer(command)` does it for a command that moves money outside the hotel: it finds the shifts, sales and bookings from the steps.
- The hotel's commands use `onBill` in `web/parts/hotel/commands/save.mjs`, with `After`.
- Tests that write steps by hand need `inTurn` too.

## One payment for many sales

A payment that covers many sales takes the turn of each of them: three steps, and one for the money. A save holds 100 steps, so that is 25 sales. One turn on
the customer in their place would be fewer steps, but a void, a return or a payment of one sale waits for the turn of that sale only, and so does the till
of an older edition. They would no longer wait for each other.

`takeAll` in `in-parts.mjs` sends as many saves as it needs, one after another, the oldest sales first. Each is complete in itself, with its own payment
entries, and has the checks of a payment of 25 sales or fewer. The next save gets the list of the sales that are still to be paid, so a sale is never in two of them, also
when nothing of the first can be seen yet. When one is refused, the dialog says what was saved and holds only the rest (`tests/pay-in-parts.test.mjs`,
`tests/pay-in-parts-server.test.mjs`).

## State

In the package: the type `turn`; every payment and its void (`in-turn`, `void-in-turn`: the shift, and the booking or the sale it is for); the close of a
shift (`close-in-turn`); and the hotel's charges, nights and check-out. A payment is voided with `Key`, its own id.

A turn is also taken on

- the customer, when a sale is put on an account, so that two sales cannot both use what is left of the credit limit;
- the booking in `ToBill`, when a sale is charged to a room, so that it cannot cross a check-out.

Goods for a layaway need no turn: the stock level is changed on the way (`SetAside`, then `Keep`), and a sale of the same goods waits for that.

The commands of the till and the hotel, and `collectOwed` in the books, are wrapped. Tried on a running server by hand-written requests: a payment and
the close of its shift, and two sales against one credit limit, sent at the same moment. One of the two is refused each time
(`tests/pos-guards-server.test.mjs`).

`cashVoucher`, `bankDeposit` and `supplierPayment` and their voids take a turn on the shift too (`in-turn`, `void-in-turn`), but only when they name one: an office
without shifts pays from its cash box and has no drawer to wait for. `tests/books-race-server.test.mjs` sends each of them and the close of its shift at nearly the same
moment, 40 times each on a running server. One of the two was refused every time. Before the rules were there, up to 39 of 40 pairs were both saved, and
the count of the closed shift left the entry out.

`projectCost` and `projectEntry` do the same when they name a shift, that is for cash of a project that goes through a drawer
(`tests/construction-race-server.test.mjs`).

## The books

An entry in the books and the close of its month had the same trouble: the entry asks whether the month is closed, the close is not written yet, and both are
saved. Tried 40 times on a running server before there was a turn: both were saved 40 times, and by the times of the database the entry came in after the
close 2 times, up to 24 ms late. It was then in a closed month, and missing from the reports that were given out for it.

There is one turn for the whole books, `Bill` = `books`. Every `journal` and every `periodClose` needs it (`in-turn`). It is one and not one for each month,
because a close also closes the empty months before it, a year end reads all of them, and a batch holds no more than 100 steps.

- `onDrawer` takes it by itself for a command that writes a journal entry, together with the turn of the shift.
- `onAllBooks` is for the close of a month or a year, for opening a month and for the opening balances. They are worked out from everything in the books, so
  they send `After`, and are made up again when somebody wrote in between.
- `inBooksTurn(ctx, steps)` is for steps written by hand.

With the turn, `tests/books-month-race-server.test.mjs` found no pair of 40 saved together: 23 times the entry was refused because the month was closed, 17 times the
entry was first, and the close was made up again with it. The cost: posting a day, a voucher and a deposit wait for each other, also from two drawers.

## What it costs

Measured on a local server that was busy with other work, so the ratio says more than the seconds. Payments on one shift, all sent at the same moment:

| At once | With a turn, until the last one is saved | Without |
| --- | --- | --- |
| 1 | 0.2 s | 0.1 s |
| 5 | 1.0 s | 0.2 s |
| 20 | 3.5 s | 0.7 s |
| 50 | 41 saved after 6.9 s, the others told to try again | 1.4 s |

One save alone costs four more steps, about a tenth of a second. Only saves on the same bill or the same drawer wait for each other: two desks with a drawer
each do not. More than about 30 on one drawer in the same second reach the 5 seconds, and `run()` sends those again.

## Limits

- A rule cannot see that a raw write skipped `After`, only that no turn was held. Rules that add up are still right then; amounts worked out from an old
  reading are checked only as far as a rule checks them.
- A raw write may leave a turn Held. Until somebody else comes to that bill or drawer, its writer can save there without waiting. After that it is in the
  way of everybody, and the owner or a supervisor clears it by saving.
- A server that was set up before Dropped or Clear existed needs `Lifecycle__AllowSelfTransition__turn__Drop=true` and
  `Lifecycle__AllowSelfTransition__turn__Clear=true`. Until then only another person than the one who left the turn can end it. The installation in `deploy/`
  reads them from the file that comes with the package.
- Check-in, check-out, cancel, no show and opening again are refused without a turn. Check-in, check-out and opening again find the booking through its `RoomTaken`,
  cancel and no show through `Key`, the booking's own id, which the caller sends and the rule compares with the booking's number.
