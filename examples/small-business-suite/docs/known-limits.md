# What the suite cannot stop

The suite refuses many mistakes and tricks by itself. Some it cannot see, because only a person knows what really happened. This page
tells you, for each part, what can go wrong, what a dishonest person could gain, and where you can see it afterwards.

Three habits catch most of it:

1. Read the day report every day, together with the cash count.
2. Give every person their own sign-in. Never share a password, above all not the one of a supervisor.
3. Now and then, compare one bill with what the guest really had.

## Hotel

**Where to look first.** Open the report "Hotel day" and go to "Prices typed by hand and cheaper than usual". It lists every such price
written on that day, with the guest, the amount, who wrote it and who approved it. Prices for nights still to come are on the day
they were written. The server itself writes down the usual price and the sign-in, so a clerk cannot change either.

| What the suite cannot stop | What a dishonest clerk could gain | Where you see it |
| :--- | :--- | :--- |
| **A typed price where you have no list price.** This is so for restaurant charges, a late check-out, "other" charges, and items without a price. | Charge the guest 500, enter 50, keep 450. | "Hotel day", "Typed by hand". Give items you sell often a price, so that a lower one needs approval. |
| **A cheaper price picked from your own price list.** A clerk may choose any price list, also one meant for groups or a quiet season. | Take the full price from the guest and enter the cheap one. Or do a friend a favor. | "Hotel day", "Cheaper than usual". The usual price is the one marked "Used first" in the room prices. Mark one for every room type: without it nothing can be compared. Switch off price lists you do not use. |
| **A longer stay at the price agreed before.** An approved low price goes on when the stay is made longer. | More nights at the low price without a new approval. | "Hotel day" of the day the stay was made longer, "Cheaper than usual". |
| **An extra bed or breakfast that is not tied to a night.** The screen asks for approval when the price is low. Another program could leave that out. | The same as with a typed price. | "Hotel day", "Typed by hand". "Approved by: Nobody" beside a low price is a reason to ask. |
| **Something that was never entered:** a guest who only paid cash, an extra person, a breakfast, a towel. | Keep the whole amount. | Nowhere in the suite. Compare the rooms cleaned and the breakfasts served with the day report. Look into a room that is free on the screen. |
| **A senior or PWD card that was not shown.** The suite asks for a number but cannot check it. | Take the full price from the guest and keep the discount. | "Discount register" report. Look for the same number with other names, and compare a few with the guests' cards. |
| **An approval given without looking, or with a borrowed password.** | Anything a supervisor may do: a lower price, a refund, a deduction. | "Activity" report. It names the clerk, the supervisor and the reason. Ask the supervisor about a few of them. |
| **An older tax setting on a charge.** The screens always take the one in force. Only another program could name an older one. | Nothing for the clerk, but the VAT on that charge would be wrong. | The VAT figures of "Hotel day" do not fit the sales. |
| **A charge moved to the bill of another guest.** Anyone at the desk may move one, because guests often pay for each other. | Move a dinner to a guest who will not look at the bill. | "Activity" report, "Charge moved": it is there for both bills, with the amount, the reason and who did it. |
| **More money written on a bill than is owed.** The screens do not take it. Another program could write it. | Nothing: the bill shows the amount as paid too much. | The bill of the guest. They cannot check out until it is given back, or the owner or a supervisor agrees. |
| **A guest put in one room of two.** The screens note every room of a booking. Another program could note only one. | Nothing directly. A second guest could be sent to the other room. | Front desk: the room is booked, but nobody is shown in it. |

"Another program" means one that signs in with a clerk's name and password and does not use our screens. Someone needs computer skills
for that. Change the password when a person leaves, and switch their sign-in off.

**When you change your prices.** The usual price is the one of the day a charge was written. A new price list does not change
what an earlier day report shows.

**Long stays and groups.** One save holds a limited number of nights. "Extras" are an extra bed and an extra breakfast each night.

| In one save | Without extras | Extra bed | Extra bed and breakfast |
| :--- | ---: | ---: | ---: |
| 1 room | 45 nights | 30 nights | 23 nights |
| 2 rooms | 22 nights | 15 nights | 11 nights |
| 5 rooms | 8 nights | 5 nights | 4 nights |
| 10 rooms | 4 nights | 2 nights | 2 nights |

A bill can grow beyond that. When you choose the rooms and dates, the screen says how many rooms to save first. Add the others on the same bill
with "Add another room", or make the stay longer there. Each of these saves is complete, but they are separate: until you have added the last
room, somebody else can still book it. For a group, add the rooms right away.

- **Calling off a large group** also takes several steps. Take rooms off the bill first, then cancel the rest. The screen says so.
- **Moving a guest to another room** works for 22 nights at a time without extras. Move the last nights first. The screen names the day.

**Cash between two shifts.** When a shift opens with less cash than the last one counted, "Hotel day" shows the difference as "Taken out between
shifts". The suite does not know where it went. Compare it with your bank slips.

## Till

| What the suite cannot stop | What it means for you | Where you see it, and what to do |
| :--- | :--- | :--- |
| **Goods of a layaway taken by the stock room.** A sale cannot take what is put aside. Counting, moving or using up stock still can. | There may be too few when the customer comes. | "Layaways" lists what is put aside. Keep those goods apart and marked. |
| **Selling below zero is switched on** in the stock settings. Then the till only warns, also for goods put aside. | Goods put aside can be sold to somebody else. | Refuse it in Setup if you take layaways. |
| **A layaway from before edition 0.3.** Nothing was put aside for it in the stock. | Another program could sell those goods. The screens do not. | Hand it over, or cancel it and start it again. |
| **Two customers joined into one.** What was bought under the old name is not in the sum the server compares with the credit limit. | A joined customer could owe more than the limit. | "Customer accounts" shows what each owes. |
| **Money collected on an account before edition 0.3.** The server cannot tell what it was for, so it still counts it as owed. | The limit is reached too early, never too late. | A supervisor can approve the sale. |
| **A sale voided by another program without its payments.** The screens void both together. | The payment stays in the drawer figures although the sale is gone. | When the shift is closed, the drawer is short by that amount. |
| **A sale to a room when the guest has checked out.** It cannot be voided any more, because the guest paid it with the stay. | - | Take the goods back and give the money back. |

## Stock

| What the suite cannot stop | What it looks like for staff | How to put it right |
| :--- | :--- | :--- |
| **A stock movement that was started and never finished.** The screens save a movement and its reason in one step, so this cannot come from them. Another program, signed in as somebody who may move stock, can start one alone. | The stock screens and reports leave it out and show what is really there. Only the till, and its report of profit by item, can show too few or too many on hand for the time being. Nothing about it is in the history of the item. | Sell or receive the item at that place, or count it and post the count. Any of these takes the unfinished movement back first. A count that agrees with the shelf is enough. |
| **A cost typed without its VAT, and marked as VAT included.** The server works out the bill from what was typed and cannot see the paper. | The bill is too low by the VAT: 560.00 where the paper says 627.20. | Compare the total on the screen with the paper before you save. To put a saved one right, enter the delivery again as it is on the paper, with a number such as "DR-77 corrected", because each number is taken once. Then open the wrong one, press "Send back or correct" and send all of it back. Bills from before an update are put right the same way. |

## Books

| What the suite does not do | What it looks like | What to do |
| :--- | :--- | :--- |
| **A Bookkeeper cannot record money from a guest or customer**, also not a cheque, a card or a bank transfer. Every such payment belongs to a shift, so that the daily cash report adds up. | The account or the bill says "A cashier records payments", and there is no button for it. Payments for a construction project are not part of this. | Tell a cashier with an open shift, a supervisor or the owner the amount and the reference number. They record it. |
| **Money out of a drawer has no date of its own.** It carries the day of the shift, because the daily cash report counts it on that day. | The voucher and the deposit show the day of the shift in place of a date box. A payment to a supplier from the drawer gets that day by itself. | Write the date of the supplier's paper in the reference or the note. Money paid straight from the bank still has its own date. |

The program never does what is in the next table. Somebody who knows how to send requests to the server without the program can.

| What the suite cannot stop | What a dishonest person could gain | Where you see it |
| :--- | :--- | :--- |
| **A journal entry of a voucher that has no voucher.** The server refuses a voucher without its entry, but not the entry alone. For a clerk it stays within what they may pay out, or needs an approval. | Nothing in the drawer: it does not count there, so taken cash shows as short. | "Journal": an entry from "Cash" whose words are in no voucher. |
| **Two amounts swapped.** In the entry of a voucher, or in a reversal, with several lines, the server checks the total, the accounts and the sides, not which amount stands at which account. | A cost shown as another kind of cost. | "Journal", open the entry and the voucher or the entry it reverses. |
| **The reversal of a voucher without its void**, by the owner, a supervisor or the bookkeeper. | The books show the cash as back while the drawer does not. | The books and the count of the drawer differ. Void the voucher: only what is missing is done. |
| **A day, a year end or an entry that did not happen**, posted by whoever keeps the books. | Reports that look better or worse than the business. | "Journal". The owner reads it before a month is closed. |
| **An entry dated before the first month in the books.** | An old figure changes the balance brought forward. | "Trial balance" of the first month. |

## Construction

| What the suite cannot stop | What it means for you | What to do |
| :--- | :--- | :--- |
| **A cost bought on account has no limit.** The approval is asked only for money that leaves at once: cash, bank and e-wallet. | A wrong amount on account shows in the costs and in what you owe before it is paid. | Look at "Post costs" and the costs of the project, and compare with the supplier's paper before you pay. |
| **An older day rate of the same worker.** The screens take the rate in force on the day. The server checks that the rate is the worker's own and had started, but not that no newer one replaced it. | Another program could pay an older rate. | The labour report shows the days and the wages of each worker. |
| **A cost and a billing at the very moment a project is closed.** Somebody closes it while somebody else saves. | One entry can stand in a closed project. | The owner opens the project again with a reason, and closes it when it is right. |
| **Goods taken from the stock for a project, and no cost written for it.** The two are separate entries, and there is no button yet that writes both. A cost "from stock" is refused without its movement. | The project looks cheaper than it was, and the books show the goods as still there. | For now, write what a project uses as a cost bought on account, and take only other goods from the stock. |
| **What a payment was for.** A payment pays the oldest billing first. Another program could name another billing of the same project that is not later than the payment. | Only the name differs. What the client owes stays right. | - |
| **Projects from before this edition** keep their amounts. A job that asked for more than its contract shows how much, and "Give it back" on its page. Payments made before name no billing. | The date of an old payment was never checked. | Look at the billings of the project. |

A server that was set up before a project could be opened again needs `Lifecycle__AllowSelfTransition__project__Reopen=true`. Until then somebody else than
the person who closed it has to open it.

## Phones and the installation

| What is not tried, or cannot be stopped | What it means for you | What to do |
| :--- | :--- | :--- |
| **No real phone was tried yet.** Only a desktop browser at the size of a phone. | A phone may ask for something else, keep less, or print differently. | Do the [ten-minute check](phone-check.md) on one Android phone and one iPhone first. |
| **A name of your own with a public certificate was not tried.** The certificate made on the shop's computer was. | The first start with such a name may need help. | Try it some days before you need it, or use the certificate made here. |
| **Entries waiting on a device are not encrypted by the suite.** They can hold a guest's name and the ID number of a senior or PWD discount, until they are sent. | Somebody who gets into an unlocked phone could read them. | Screen lock, one person for each phone, wait for "Everything is sent" before handing it over. The README says why. |
| **A device that is lost or broken before it sent its entries.** | Those entries are gone. Nobody can see that they existed. | Look at the bottom of the screen for what waits. After a loss, compare the last hours with your paper. |
| **An entry that was not accepted is sent again as it was typed.** The suite never changes it. | After an update, a delivery that an older page kept can be refused every time. | Press "Not accepted". All that was typed is there, and can be printed. Take it out and type it again. It stays readable under "Taken out on this device", without ID numbers. |
| **Goods that were never in stock cannot be received or sold without internet.** The device cannot tell whether another one has them. | The page says that the server could not be reached, and keeps what was typed. | Save it when the internet is back. |
| **Two devices without internet do not see each other.** | Both may give away the same room. The second is refused when it is back. | Use one device for the desk while the internet is gone. |
| **An approval needs the internet**, because the server checks the password. | Voids, refunds and lower prices by a clerk wait until it is back. | Write them down, or let a supervisor sign in. |
| **Accounts are made only by the administrator of the server**, with the setup tool. The owner's screens cannot make one, or give a new password to somebody who forgot. | A new or forgetful person waits for whoever looks after the server. | Everybody who is signed in changes their own password in Setup, My account. For the rest, Setup, Staff shows the command. |
