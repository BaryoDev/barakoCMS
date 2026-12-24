# Two people at once

Rules read other entries: a bill is settled when its charges and payments add up, a drawer when its payments do. Two saves that write different entries
do not see each other, so each can pass alone and be wrong together: a charge and a check-out, a payment and the close of its shift, a refund and the
void of the same payment.

## The turn

An entry of the type `turn` (`Bill`, `Shift`, `After`) makes them wait for each other. Its states are Asked, Held, Done, and it is unique by `Bill`
and by `Shift` while it is Asked. Every save that changes a bill, a sale or a drawer does this in one batch:

1. create the turn, and 2. `Take` it. The store lets one save at a time do this for the same bill or shift; the next one waits up to 5 seconds.
3. its own steps. Their rules now read everything the save before it wrote, and they refuse when no turn is Held.
4. `Done`.

`After` is how many turns the command saw before it read the bill. When more were Done since, `Take` is refused with "Somebody else changed this at the
same moment", because the amounts in the steps come from what was read. `run()` in `web/engine/run.mjs` then runs the command again, up to 6 times: it
reads the new state and fits in, or says why it cannot. The person sees no error unless there is a reason. Nothing is changed by an attempt that lost.

Without internet, or while something of this device still waits to be sent, `After` is left out: only the rules decide when it is sent.

Two steps for asking and taking are needed: the rules of a step are checked before the store waits, so the count has to be in the step after it.

## In a command

- `inTurn(ctx, { bills, shifts }, steps, seen)` in `turns.mjs` puts the turns around the steps. Bills come first, then shifts, each sorted, so that two
  saves never hold what the other waits for.
- `onDrawer(command)` does it for a command that moves money outside the hotel: it finds the shifts, sales and bookings from the steps.
- The hotel's commands use `onBill` in `web/parts/hotel/commands/save.mjs`, with `After`.
- Tests that write steps by hand need `inTurn` too.

## State

The hotel's part is in the package: charges, nights, check-out. The hotel's own payments, refunds, voids and shift closing take turns as well, so two
desks that use these commands cannot cross. What follows is still to be added to `shared.json`, `inventory.json` and `books.json`. Until then a program
that skips the turn, and the commands of the till, stock and books, can still put money in a shift while it is being closed.

1. Move `contentTypes.turn`, `selfTransitions.turn` and every `<role>/turn` grant from `hotel.json` to `shared.json`, unchanged. The packages without a
   hotel need them. Owner, Supervisor, Front desk, Cashier and Bookkeeper write money, so all five have the grant.
2. `payment`: a field, `Key` in the `requiredFields` of `Void`, and two rules.

   ```json
   {"name":"Key","displayName":"Own id","type":"string"}
   ```

   ```json
   {
    "name": "in-turn", "when": "Save",
    "let": [ {"kind":"field","ref":"{{RefundOf}}","contentType":"payment","field":"Sale","as":"sale"} ],
    "all": [
     {"kind":"count","contentType":"turn","where":"Shift={{Shift}}","state":"Held","op":"gt","value":"0"},
     {"kind":"count","contentType":"turn","where":"Bill={{Booking}}","state":"Held","op":"gt","value":"0","if":[{"kind":"field","field":"Booking","op":"notEmpty","value":""}]},
     {"kind":"count","contentType":"turn","where":"Bill={{let.sale}}","state":"Held","op":"gt","value":"0","if":[{"kind":"field","field":"let.sale","op":"notEmpty","value":""}]}
    ],
    "message": "Somebody else may be saving on the same bill or shift. Take a turn on it first, in the same step."
   },
   {
    "name": "void-in-turn", "when": "Transition", "transition": "Void",
    "let": [ {"kind":"sum","contentType":"payment","where":"RefundOf={{Key}}","state":"Posted","sum":"Amount","as":"given"} ],
    "all": [
     {"kind":"field","ref":"{{Key}}","contentType":"payment","field":"Number","op":"eq","value":"{{Number}}","message":"A payment is voided under its own id."},
     {"kind":"count","contentType":"turn","where":"Shift={{Shift}}","state":"Held","op":"gt","value":"0"},
     {"kind":"count","contentType":"turn","where":"Bill={{Booking}}","state":"Held","op":"gt","value":"0","if":[{"kind":"field","field":"Booking","op":"notEmpty","value":""}]},
     {"kind":"count","contentType":"turn","where":"Bill={{Sale}}","state":"Held","op":"gt","value":"0","if":[{"kind":"field","field":"Sale","op":"notEmpty","value":""}]},
     {"kind":"field","field":"let.given","op":"lte","value":"0","message":"Part of this payment was given back. Void that refund first."}
    ],
    "message": "Somebody else may be saving on the same bill or shift. Take a turn on it first, in the same step."
   }
   ```

   The commands that void a payment must then send `Key: payment.id`: `voidPayment` (hotel) and `voidSale` (till).
3. `shift`:

   ```json
   {
    "name": "close-in-turn", "when": "Transition", "transition": "Close",
    "all": [ {"kind":"count","contentType":"turn","where":"Shift={{Key}}","state":"Held","op":"gt","value":"0"} ],
    "message": "Somebody else may be saving on the same bill or shift. Take a turn on it first, in the same step."
   }
   ```

4. `supplierPayment`, `cashVoucher`, `bankDeposit`: the same count on `Shift={{Shift}}`, on Save and on Void, with `if` Shift notEmpty.
5. Wrap the commands that move money: `export const sell = onDrawer(selling.sell)`. In the till: closeShift, sell, startLayaway, addLayawayDeposit,
   releaseLayaway, cancelLayaway, collect, returnGoods, voidSale. In the stock: paySupplier, voidSupplierPayment. In the books: payVoucher,
   depositToBank, voidVoucher, voidDeposit, collectOwed.

Add the rules and the commands in one change: with only the rules, the till cannot sell.

Tried as a whole on a copy, against a running server: a sale and the close of its shift sent at the same moment, 50 rounds, one of the two refused each
time and no payment left out of a count. Tests that write a payment, voucher, deposit or closing by hand need `inTurn` in the same change: those in
`books-*.test.mjs` and one in `hotel-money.test.mjs`.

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
- A raw write may leave a turn Held. It is a finished save, so nobody waits for it, but a later raw write on that bill would find a turn that is not its own.
- Check-in, check-out, cancel, no show and opening again are refused without a turn. Check-in, check-out and opening again find the booking through its `RoomTaken`,
  cancel and no show through `Key`, the booking's own id, which the caller sends and the rule compares with the booking's number.
