# What the suite cannot stop

The suite refuses many mistakes and tricks by itself. Some it cannot see, because only a person knows what really happened. This page
tells you, for each part, what can go wrong, what a dishonest person could gain, and where you can see it afterwards.

Three habits catch most of it:

1. Read the day report every day, together with the cash count.
2. Give every person their own sign-in. Never share a password, above all not the one of a supervisor.
3. Now and then, compare one bill with what the guest really had.

## What the "Activity" report lists

"Reports", "Activity" is there for the owner and the supervisors of every business. It lists who did what that takes or may take money from
you: discounts, lower prices, cancelled bookings, no-shows, changed dates, voids, refunds, goods taken back, quantities lowered on a sale
before it was paid, drawers that were over or short, stock written off, supplier payments, money paid out, entries by hand in the books, and
changed prices and credit limits. Most of it is read from the records themselves, so it also shows what was done before this edition, or
with another program.

It does not list:

- **What somebody tried and was refused.** The suite says no and keeps nothing of it. Ask your staff now and then whether something did not work.
- **Everyday work:** a sale at the list price, a stay at the usual price, stock moved between two places, opening stock, a bank deposit, and the
  daily costs and wages of a project. Each has its own list or report.
- **What a price, a commission or a credit limit was before,** when it was changed before this edition or with another program. Only the last one
  is kept. Prices of items with a cost are the exception: each change is kept.

## Hotel

**Where to look first.** Open the report "Hotel day" and go to "Prices typed by hand and cheaper than usual". It lists every such price
written on that day, with the guest, the amount, who wrote it and who approved it. Prices for nights still to come are on the day
they were written. The server itself writes down the usual price and the sign-in, so a clerk cannot change either.

| What the suite cannot stop | What a dishonest clerk could gain | Where you see it |
| :--- | :--- | :--- |
| **A typed price where you have no list price.** This is so for restaurant charges, a late check-out, "other" charges, and items without a price. | Charge the guest 500, enter 50, keep 450. | "Hotel day", "Typed by hand". Give items you sell often a price, so that a lower one needs approval. |
| **A cheaper price picked from your own price list.** A clerk may choose any price list, also one meant for groups or a quiet season. | Take the full price from the guest and enter the cheap one. Or do a friend a favor. | "Hotel day", "Cheaper than usual". The usual price is the one marked "Used first" in the room prices. Mark one for every room type: without it nothing can be compared. Switch off price lists you do not use. |
| **A night without a charge.** The guest cannot check out and the booking is not settled until the night is charged, or the owner or a supervisor agrees. While the guest is still here nothing is refused. | Let somebody sleep for free until they leave. | "Hotel day", "Nights without a charge", and a notice when the day is posted to the books. |
| **Tonight's room set free by another program while the guest is in it.** The charge stays on the bill, because taking it off needs an approval. | Nothing directly. The room could be given to a second guest. | Front desk: the guest is in the house and has no room for tonight. |
| **An extra bed or breakfast that is not tied to a night.** The screen asks for approval when the price is low. Another program could leave that out. | The same as with a typed price. | "Hotel day", "Typed by hand". "Approved by: Nobody" beside a low price is a reason to ask. |
| **Something that was never entered:** a guest who only paid cash, an extra person, a breakfast, a towel. | Keep the whole amount. | Nowhere in the suite. Compare the rooms cleaned and the breakfasts served with the day report. Look into a room that is free on the screen. |
| **A senior or PWD card that was not shown.** The suite asks for a number but cannot check it. | Take the full price from the guest and keep the discount. | "Discount register" report. Look for the same number with other names, and compare a few with the guests' cards. |
| **An approval given without looking, or with a borrowed password.** | Anything a supervisor may do: a lower price, a refund, a deduction. | "Activity" report. It names the clerk, the supervisor and the reason. Ask the supervisor about a few of them. |
| **An older tax setting on a charge.** The screens always take the one in force. Only another program could name an older one. | Nothing for the clerk, but the VAT on that charge would be wrong. | The VAT figures of "Hotel day" do not fit the sales. |
| **A charge moved to the bill of another guest.** Anyone at the desk may move one, because guests often pay for each other. | Move a dinner to a guest who will not look at the bill. | "Activity" report, "Charge moved": it is there for both bills, with the amount, the reason and who did it. |
| **More money written on a bill than is owed.** The screens do not take it. Another program could write it. | Nothing: the bill shows the amount as paid too much. | The bill of the guest. They cannot check out until it is given back, or the owner or a supervisor agrees. |
| **A guest put in one room of two.** The screens note every room of a booking. Another program could note only one. | Nothing directly. A second guest could be sent to the other room. | Front desk: the room is booked, but nobody is shown in it. |

"Another program" means one that signs in with a clerk's name and password and does not use our screens. Someone needs computer skills
for that. When a person leaves, lock their sign-in the same day: `node tools/setup-business.mjs --left maria`. Marking them as left in Setup, Staff
only takes the name off the lists. The screen says so until the sign-in is locked.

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
- **Other dates before the guest comes** work for 24 nights of one room, or 12 nights of two rooms, at a time. Move one room at a time when there are
  more, or make the stay shorter first. All of a step is saved together, so the guest always has the old nights or the new ones.
- **Moving a guest to another room** works for 22 nights at a time without extras. Move the last nights first. The screen names the day.

**Leaving early.** Once a guest has checked in, tonight counts as used, also in the morning. Giving it back needs the owner or a supervisor, tomorrow
and later do not. A night given up without internet and sent after midnight is a night that is over by then, so it can be refused. Do it again
with an approval.

**A longer stay at an agreed price** asks for the approval again, because it was agreed for the nights then. A price from the list goes on as it is.

**A deduction from a whole bill with different rates**, for example when your VAT registration started during the stay, is one line for each rate.
To take it back, void each of them. The screen says when another one is left.

**Cash between two shifts.** When a shift opens with less cash than the last one counted, "Hotel day" shows the difference as "Taken out between
shifts". The suite does not know where it went. Compare it with your bank slips.

**After some years.** Reports never show a part of the entries as if it were all of them. When there are too many, the page says so and shows no figures. Then choose fewer days.

| What the suite does not do | What it looks like | What to do |
| :--- | :--- | :--- |
| **A booking that nobody checked in or cancelled** leaves the lists of the front desk 60 days after its last day. | "Open bookings" says how many there are. | Look in "All bookings" with the status "Reserved", and cancel them or mark that nobody came. |
| **Looking for a room in the bookings of all years**, when there are more than 2,000 bookings. | "All bookings" asks for days. | Choose the days of arrival as well. |
| **The guest ledger is compared with the books only when the day is posted.** | It says "Not compared with the books". | Post the day, then open the report again. |
| **The first guest ledger after an update of an old hotel**, or after a change on a day long ago, adds up all years once. | It takes longer that one time. | Let the owner or a supervisor open it once, or post a day. After that it is quick. |

## Till

| What the suite cannot stop | What it means for you | Where you see it, and what to do |
| :--- | :--- | :--- |
| **Goods of a layaway taken by the stock room.** A sale cannot take what is put aside. Counting, moving or using up stock still can. | There may be too few when the customer comes. | "Layaways" lists what is put aside. Keep those goods apart and marked. |
| **Selling below zero is switched on** in the stock settings. Then the till only warns, also for goods put aside. | Goods put aside can be sold to somebody else. | Refuse it in Setup if you take layaways. |
| **A layaway from before edition 0.3.** Nothing was put aside for it in the stock. | Another program could sell those goods. The screens do not. | Hand it over, or cancel it and start it again. |
| **Two customers joined into one.** What was bought under the old name is not in the sum the server compares with the credit limit. | A joined customer could owe more than the limit. | "Customer accounts" shows what each owes. |
| **Money collected on an account before edition 0.3.** The server cannot tell what it was for, so it still counts it as owed. | The limit is reached too early, never too late. | A supervisor can approve the sale. |
| **A customer who buys on account and has no credit limit yet.** Since edition 0.3.40 every such sale or stay needs the owner or a supervisor. | A cashier who could sell on account before has to ask now. | Open the customer in "Customer accounts" and write a credit limit. Up to it no approval is needed. |
| **A sale voided by another program without its payments.** The screens void both together. | The payment stays in the drawer figures although the sale is gone. | When the shift is closed, the drawer is short by that amount. |
| **A second shift of the same person for yesterday.** One shift per person and day can be open, one per drawer. A shift for yesterday needs no approval, because sales made without internet before midnight arrive after it. | Somebody could open one for yesterday beside the one of today. | "Entered late" in the list of shifts and on the shift report. New sales never go into it by themselves. |
| **A sale that was only typed.** It is not on the server until it is paid or held. The screens ask why a line is taken off or the sale is cancelled, and for a supervisor unless you switched that off in Setup, Business. Another program could leave the note out, with the setting on or off, and so could a cashier who clears the browser before the note is sent. | Goods could be handed over and the money kept, and "Activity" would not say so. | Count the stock often. With the setting off, read "Line taken off a sale" and "Sale cancelled before payment" in "Activity" every day. |
| **A smaller quantity on a sale that is not paid yet.** The till asks for no reason and no approval, because a mistyped quantity is daily work. It lists every line that ends lower than it was, with the cashier, the goods, from, to and the worth, when the sale is paid, held, put aside or cancelled. Another program could leave the note out, and so could a cashier who clears the browser before that. | The same as above, for part of a line. | "Quantity lowered on a sale" in "Activity". Many of one person are a reason to ask, and to count the stock. |
| **What goods cost can be read by a cashier who knows how.** No till screen or print shows it, but the server gives the cost of items, sale lines and stock to the till, which needs it to write the value of what leaves the stock. | A cashier with another program could see what you paid for the goods. | Nowhere in the suite. |
| **A sale to a room when the guest has checked out.** It cannot be voided any more, because the guest paid it with the stay. | - | Take the goods back and give the money back. |

## Stock

| What the suite cannot stop | What it looks like for staff | How to put it right |
| :--- | :--- | :--- |
| **A stock movement that was started and never finished.** The screens save a movement and its reason in one step, so this cannot come from them. Another program, signed in as somebody who may move stock, can start one alone. | The stock screens and reports leave it out and show what is really there. Only the till, and its report of profit by item, can show too few or too many on hand for the time being. Nothing about it is in the history of the item. | Sell or receive the item at that place, or count it and post the count. Any of these takes the unfinished movement back first. A count that agrees with the shelf is enough. |
| **A cost typed without its VAT, and marked as VAT included.** The server works out the bill from what was typed and cannot see the paper. | The bill is too low by the VAT: 560.00 where the paper says 627.20. | Compare the total on the screen with the paper before you save. To put a saved one right, enter the delivery again as it is on the paper, with a number such as "DR-77 corrected", because each number is taken once. Then open the wrong one, press "Send back or correct" and send all of it back. Bills from before an update are put right the same way. |
| **Goods that left under a name nobody can explain**, before this edition: "moved out" and arrived nowhere, or a voided sale that was never voided. New ones are refused: what has no counterpart is an adjustment with a reason. | "Past counts and corrections" and the report of adjustments show them with "Nothing explains it". A delivery that never came into the stock is not among them. | Ask who did it, count the item and post the count. |
| **The value of goods that are found, or that a shop opens with.** The server accepts up to twice the usual cost of one piece without asking. The usual cost is the average cost in the stock, or the cost on the item when that is higher. Above that the owner or a supervisor approves it. An item without any cost needs the approval for every value. | Somebody can still write goods in at up to twice their cost. | The report of adjustments shows each one with its value. |
| **A stock entry with a wrong day.** It is refused when the day does not exist, is later than today, or is in a month that is closed. A day in the past, in an open month, is accepted: an entry made yesterday without internet has to come in. | The entry is in the report of that day. | Post the days of the month again before you close it. |
| **A device whose clock is wrong and that has had no internet since it was opened.** It cannot know that its clock is wrong. | An entry of a day that is still to come is refused when it is sent, and waits under "Not accepted". A clock that runs behind is only seen when it is a day or more. | Set date and time to automatic. Take the entry out and enter it again. |
| **Goods moved to another place, or a pack opened, and only the first half was saved.** The screens save both in one step. Another program may leave one half. | The next movement of that item at that place finishes the first half, so that the till can go on. The report of adjustments shows it with "Nothing explains it". | Count the item at both places. |
| **A sign-in that no staff entry names.** The server cannot see its position. Its permissions still hold. | It can post the difference of a count, when its role may write stock. | Setup, Staff shows who is linked. `node tools/setup-business.mjs --sign-in "Maria Reyes=maria"` links one. |
| **Which pieces of a lot were sold.** Stock is not kept by lot. | "Expiry dates" lists what was delivered, with the days left. It cannot say how many of a lot are still on the shelf. | Look at the dates on the shelf, and sell the oldest first. |
| **The VAT in the cost of goods that came in without a delivery**: opening stock, the first count of an item in a place, or goods found where none were before. They are taken in at the cost on the item, with the VAT in it, because no supplier's bill is there to claim it from. | Such goods show less profit in the sales report until they are sold. Ten pumps counted at a cost of 1,064.00 are worth 10,640.00, not 9,500.00. One sold at 1,324.04 shows a profit of 118.18, where a pump from a delivery shows 232.18. | Before the count, write the cost without VAT on the item, post the count, and write the old cost back. Goods from a delivery are always worth their cost without the VAT you can claim. Ask your accountant which is right for you: question 21 in "accountant-questions.md". |

## Books

| What the suite does not do | What it looks like | What to do |
| :--- | :--- | :--- |
| **A Bookkeeper cannot record money from a guest or customer**, also not a cheque, a card or a bank transfer. Every such payment belongs to a shift, so that the daily cash report adds up. | The account or the bill says "A cashier records payments", and there is no button for it. Payments for a construction project are not part of this. | Tell a cashier with an open shift, a supervisor or the owner the amount and the reference number. They record it. |
| **Money out of a drawer has no date of its own.** It carries the day of the shift, because the daily cash report counts it on that day. | The voucher and the deposit show the day of the shift in place of a date box. A payment to a supplier from the drawer gets that day by itself. | Write the date of the supplier's paper in the reference or the note. Money paid straight from the bank still has its own date. |
| **An entry of an earlier edition with a date that does not exist, or that is still to come**, such as 2026-13-05 or 2062. New ones are refused. | One that is no day of the calendar stands in no month, so no month or year after it can be closed. "Close a month" names it. | Open it there, press "Reverse it", and write it again with the right date. The reversal gets the same date, so no report shows either. If its month is closed already, the owner opens that month first. |
| **Who wrote an entry of an earlier edition** is shown only while nobody changed it since. | A voucher that was voided, or a month that was opened again, has no "Written by". | Entries written from now on keep the sign-in, and the server fills it in, not the person who sends it. |
| **A customer or a supplier who gets another name keeps the old one in the books.** An entry holds the name as it was, and not who it is. | The days that were posted stay as they are and do not have to be posted again. In the ledger of what customers owe (1120) and of what is owed to suppliers (2010) the entries before the change have the old name in the note, and those after it the new one. The totals are right. | For what one person owes, use "Customer accounts", "Owed by customers" or the page of the supplier. They go by the person, not by the name. |

The program never does what is in the next table. Somebody who knows how to send requests to the server without the program can.

| What the suite cannot stop | What a dishonest person could gain | Where you see it |
| :--- | :--- | :--- |
| **A journal entry of a voucher that has no voucher.** The server refuses a voucher without its entry, but not the entry alone. For a clerk it stays within what they may pay out, or needs an approval. | Nothing in the drawer: it does not count there, so taken cash shows as short. | "Journal": an entry from "Cash" whose words are in no voucher. |
| **Two amounts swapped.** In the entry of a voucher, or in a reversal, with several lines, the server checks the total, the accounts and the sides, not which amount stands at which account. | A cost shown as another kind of cost. | "Journal", open the entry and the voucher or the entry it reverses. |
| **The reversal of a voucher without its void**, by the owner, a supervisor or the bookkeeper. | The books show the cash as back while the drawer does not. | The books and the count of the drawer differ. Void the voucher: only what is missing is done. |
| **A day, a year end or an entry that did not happen**, posted by whoever keeps the books. | Reports that look better or worse than the business. | "Journal". The owner reads it before a month is closed. |
| **An entry in the month that is being closed**, by somebody who once left a turn on the books open on purpose and then writes without a turn at the very moment of the close. The program always takes its own turn. | One entry more in a month whose reports were given out. | "Close a month" shows how many entries each month holds. |
| **An entry dated before the first month in the books.** | An old figure changes the balance brought forward. | "Trial balance" of the first month. |

## Construction

| What the suite does not do | What it looks like | What to do |
| :--- | :--- | :--- |
| **A cost on account of an earlier edition does not say who is owed.** It still counts in what you owe, and a page that was open since before the change can send one more. | "Owed to suppliers" has a line "No supplier named", and "Suppliers" says how much it is. | Press "Look at it" there and name the supplier. Then the cost is paid from the page of the supplier. |
| **An old bill of a project that you paid with a voucher** stands with no supplier: the voucher is counted there, for the oldest bill first. | "No supplier named" shows what is left after your vouchers. | Name only the costs that are still open. Do not name one that a voucher already paid. |
| **The supplier of a cost is not changed.** | There is no button for it. | Take the cost back with a reason and post it again. |

| What the suite cannot stop | What it means for you | What to do |
| :--- | :--- | :--- |
| **A cost bought on account has no limit.** The approval is asked only for money that leaves at once: cash, bank and e-wallet. | A wrong amount on account shows in the costs and in what you owe before it is paid. | Look at "Post costs" and the costs of the project, and compare with the supplier's paper before you pay. |
| **An older day rate of the same worker.** The screens take the rate in force on the day. The server checks that the rate is the worker's own and had started, but not that no newer one replaced it. | Another program could pay an older rate. | The labour report shows the days and the wages of each worker. |
| **A cost and a billing at the very moment a project is closed.** Somebody closes it while somebody else saves. | One entry can stand in a closed project. | The owner opens the project again with a reason, and closes it when it is right. |
| **Goods taken from the stock for a project, and no cost written for it.** The two are separate entries, and there is no button yet that writes both. A cost "from stock" is refused without its movement. | The project looks cheaper than it was, and the books show the goods as still there. | For now, write what a project uses as a cost bought on account, and take only other goods from the stock. |
| **Goods bought for a project are not charged to it by themselves.** "For which project or site" on a purchase order is a note. | The order, its paper and the delivery show the name, and the project shows no cost of them. | Enter the cost in the project, under its costs. |
| **What a payment was for.** A payment pays the oldest billing first. Another program could name another billing of the same project that is not later than the payment. | Only the name differs. What the client owes stays right. | - |
| **Projects from before this edition** keep their amounts. A job that asked for more than its contract shows how much, and "Give it back" on its page. Payments made before name no billing. | The date of an old payment was never checked. | Look at the billings of the project. |
| **An entry of an earlier edition dated in the future**, such as 2062 for 2026. New ones are refused. | It is in no report of today, and a payment of today cannot be for it. The page of the project says so. | Cancel it, the newest first. It is cancelled on its own date. Then enter it again. |
| **Cash of a project whose shift is closed.** The report of that shift is final. Cancelling the payment, or taking the cost back, goes through a drawer that is open now. | The report of that later shift shows the cash. | Open a shift first. |
| **A project cost written before this edition does not say who wrote it.** | A site engineer cannot take it back, not even the own one. | The bookkeeper, a supervisor or the owner takes it back. |

A server that was set up before a project could be opened again needs `Lifecycle__AllowSelfTransition__project__Reopen=true`. Until then somebody else than
the person who closed it has to open it.

## After many years

The suite never shows a part of the entries as if it were all of them. When there are more than it can read, it says "There is too much to read
at once" and shows no figure, and nothing is decided on a part. What somebody owes, a credit limit, the stock and the balances of the books do
not need all entries of all years: once a month they are kept, and only what was entered since is read. The numbers here are for a busy shop,
with 300 sales a day and 5 items on each.

| What stays limited | What it means for you | What to do |
| :--- | :--- | :--- |
| **Saving gets slower with every entry ever made, on your own server.** For each line sold the server looks through all lines sold before, and for each night through all charges and room nights. Measured with a year of entries, 40 sales of 3 items and 10 one-night bookings a day: a sale took 13 to 15 seconds, a booking 2.3 to 2.6, a payment about 2. On a nearly empty server they take 1.3, 0.6 and 0.3. | Customers wait. When five people saved a sale at the same moment after such a year, some were told that the server is too slow, and their sale was not saved. | Pressing the same button again does not save it twice. For a shop this is not good enough after some months. It needs a change in the server program, which was tried and brings a sale back to about 1 second, but is not in it yet. |
| **One look reads 60,000 entries at most.** That is 40 days of the items sold in such a shop, or 200 days of its sales. | A till report or the activity list of a longer time is refused. A long month can take a minute. | Choose one month at a time. The income statement in "Books" adds up a whole year. |
| **The first time the balances are kept in a business that is years old.** It is done in the background, after the owner, a supervisor or the bookkeeper opened a page such as "Customer accounts", "Trial balance" or "Stock on hand", or posted a day. | It can take some minutes, and until then those pages are slow. If the page is closed too early, it starts again the next time. | Leave the page open for a while, once. |
| **Something entered late, for a month whose balances were kept.** | Every figure is right at once. Pages are slower until the month is kept again, which happens by itself. | Nothing. |
| **Somebody sells while the balances are being kept.** What was added up is kept only when nothing came in between. Otherwise it is added up again, and after three tries it is left for the next time such a page is opened. | Every figure is right. In a shop that never stops selling, the pages can stay slower for a day. | Open "Stock on hand" once before the shop opens. |
| **Days that were never posted to the books.** The list of days to post begins after the last closed month. | With years of open months the list takes long, or is refused. | Post the days and close the months in "Books". |
| **Without internet a device holds the newest entries.** | An account, a statement or a figure that needs older ones is refused until the device is connected. | Look at old accounts while you have internet. |
| **Lists for a look, not for a sum,** such as earlier shifts, transfers and the finished orders, show the newest ones and say so. | An older one is not in the list. | The list says where the older ones are found. |

## Phones and the installation

| What is not tried, or cannot be stopped | What it means for you | What to do |
| :--- | :--- | :--- |
| **More than about forty people who save a booking in the same second.** Every booking takes the next number, so they wait in line, and the server gives up on a save after 30 seconds. Measured on a computer with 4 processors and 80 connections to the database: 20 at once, nineteen times, and 40 at once, eight times, without one error. The last one waited 9 to 26 seconds for 20, and 22 to 35 seconds for 40. With 60 at once 45 of 240 saw an error, and with 200 at once between none and 129 of them did. | The page says that the server is slow. A page stops waiting after 30 seconds, and in 18 of 110 such cases the booking was saved all the same. When the server itself had given up, nothing was saved in any of 439 cases. No room was booked twice and no amount or number was wrong. | Press the same button again and do not enter it anew. The server knows what it has and does not save it twice. A business with a few desks does not get there. |
| **No real phone was tried yet.** Only a desktop browser at the size of a phone. | A phone may ask for something else, keep less, or print differently. | Do the [ten-minute check](phone-check.md) on one Android phone and one iPhone first. |
| **A name of your own with a public certificate was not tried.** The certificate made on the shop's computer was. | The first start with such a name may need help. | Try it some days before you need it, or use the certificate made here. |
| **Entries waiting on a device are not encrypted by the suite.** They can hold a guest's name and the ID number of a senior or PWD discount, until they are sent. | Somebody who gets into an unlocked phone could read them. | Screen lock, one person for each phone, wait for "Everything is sent" before handing it over. The README says why. |
| **A device that is lost or broken before it sent its entries.** | Those entries are gone. Nobody can see that they existed. | Look at the bottom of the screen for what waits. After a loss, compare the last hours with your paper. |
| **An entry that was not accepted is sent again as it was typed.** "Send again" never changes it. | After an update, a delivery that an older page kept can be refused every time. | Press "Not accepted". All that was typed is there, and can be printed. Take it out and type it again. It stays readable under "Taken out on this device", without ID numbers. |
| **Two devices wrote on the same account while one had no internet.** Each entry has its place in the account, so the later one is refused. | Money you took or paid is not in the records until somebody settles it. | Press "Not accepted", then "Enter it again". It shows what others entered since and what is owed now, and sends the payment as it was typed on one press. This is there for one payment, deposit, use of a deposit or collection on one bill, sale, layaway or project, and for one payment to a supplier. |
| **"Enter it again" is not there for the rest of what is refused that way**: a billing of a project, or giving money back to its client, a sale on account, one collection spread over several bills, a refund, workers' days, and whatever needed an approval. The suite works these out from more than their own facts, so they could come out as another entry. | They wait on the device. | Look at the record, take the entry out and enter it anew on its own screen. |
| **The same money entered on two devices.** "Enter it again" says when somebody else entered the same amount since, but it cannot know whether it is the same money. | A payment counted twice. | Compare with the paper or the cash before you press "Send it like this". |
| **What is entered behind an entry that was not accepted is in no list and no figure of that device yet.** The message says so. | A stock count or a balance there leaves it out until the first one is settled. | Settle what is not accepted first. |
| **One tab for each browser.** A second tab says that the suite is already open. | - | Use the first tab, or close it and load the second again. |
| **A page opened at `localhost` or `127.0.0.1` is not kept for work without internet**, unless the server's `config.json` says `"offline": true`, as the one in `deploy/` does. | Without internet it does not open. | Look in Setup, This device, before you count on it. It says "Not from this address" when it is not kept. |
| **Goods that were never in stock cannot be received or sold without internet.** The device cannot tell whether another one has them. | The page says that the server could not be reached, and keeps what was typed. | Save it when the internet is back. |
| **Two devices without internet do not see each other.** | Both may give away the same room. The second is refused when it is back. | Use one device for the desk while the internet is gone. |
| **An approval needs the internet**, because the server checks the password. | Voids, refunds and lower prices by a clerk wait until it is back. | Write them down, or let a supervisor sign in. |
| **Accounts are made only by the administrator of the server**, with the setup tool. The owner's screens cannot make one, or give a new password to somebody who forgot. | A new or forgetful person waits for whoever looks after the server. | Everybody who is signed in changes their own password in Setup, My account. For the rest, Setup, Staff shows the command. |
