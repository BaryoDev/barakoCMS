# Pilot week for a small hotel

For seven days the hotel uses the suite beside its present method. The present method stays the real one. The suite is only being
tested.

Four rules for the whole week:

1. **The present method decides.** Rooms, prices, discounts and money follow the way the hotel works today.
2. **The suite does not issue official receipts or invoices.** Keep using your registered ones for every sale, as you do now. Every page
   the suite prints says "Not an official receipt". Do not give a printout to a guest in place of an invoice.
3. **Guests come first.** If the desk is busy, serve the guest with the present method and enter it in the suite later in the same shift.
4. **Do not make the numbers match.** A difference is what we want to find. Write it down and leave both sides as they are.

Words in **bold** are the words on the screen.

## Before the week

### Set up: two or three days before

The computer comes first. Somebody at ease with computers installs the suite as the [README](../README.md) says, on a computer that stays on
at the hotel. Building the server the first time takes from several minutes to half an hour, mostly waiting. The hotel's part is about an hour, for ten rooms.

| Step | Who | What | Minutes |
| ---: | :--- | :--- | ---: |
| 1 | Owner | Write the rooms in `rooms.csv`: number, type, floor, how many guests, price, price with breakfast, extra bed, extra breakfast | 15 |
| 2 | Owner | Write the staff in `staff.csv`: name, position, sign-in name. Every person has a line, nobody shares one. The hotel positions are Owner, Supervisor, Front desk, Cashier, Housekeeping | 5 |
| 3 | Installer | Run the setup tool with the two files. It makes the rooms, the prices, the ways to pay and the accounts. Only this tool makes accounts and new passwords, gives another role and locks somebody out (`--sign-in`, `--new-password`, `--role`, `--left`), not the owner's screens. The first passwords are in a file it names: give each person their own on paper, then put the file away | 10 |
| 4 | Installer | Do the [phone check](phone-check.md) on every phone, tablet and computer the desk will use | 10 each |
| 5 | Owner | **Setup, Business**: address, check-in and check-out times, the late check-out price, how much a clerk may pay out in a day | 5 |
| 6 | Owner | **Setup, Tax and discounts**: read the rates it starts with. If the hotel is not registered for VAT, or has a service charge, press **Add rates**. New rates count from tomorrow at the earliest, so do this at least a day before. Leave **Confirmed by** empty until an accountant has agreed | 5 |
| 7 | Owner | **Setup, Items**: the ten things you charge most often. An extra bed and an extra breakfast are already on the list of a room that has a price for them | 7 |
| 8 | Everybody | Sign in once, then **Setup, My account**: change the first password to one of your own. It needs the connection | 2 each |
| 9 | Owner | Compare **Setup, Rooms** and **Setup, Room prices** with your own price list | 5 |

A senior or a person with a disability who shares a room: the suite starts with **Their share of the room**. If your hotel gives the discount on the
whole room today, keep doing so on your side and leave the suite as it is. The sheet will show a difference, and that is fine. Your accountant
decides which is right.

### The evening before: guests and bookings already on your list

Allow two to three minutes for each booking.

A front desk clerk does this with his or her own sign-in.

1. **Hotel, Shift**. Leave every count empty, write "Set-up" as the **Drawer**, and press **Open the shift**. It starts with PHP 0.00. This is the
   set-up shift. Nobody compares it.
2. Guests who are in the hotel now: **New booking**, **Coming later**. Use the first day of the pilot as the arrival date, and their real room.
   Leave out the nights already slept. On the first morning, open each of them and press **Check in**.
3. Bookings that arrive during the week: the same way, with their own dates. **Save booking**.
4. Money you already hold for those nights: type it in **Deposit now** and choose how it was paid. The bill then says that a deposit is held.
5. **Shift**, **Count and close the shift**. Type pieces of bills that add up to **Cash that should be there**, then **Close the shift**.
6. **Room calendar**. Compare every room with your present list. Open a name to correct a booking.

### Train two people: 30 minutes

Train the two people who will do most of the shifts. Use made-up guests, and cancel or check out the test bookings afterwards.

| Minutes | Practise |
| ---: | :--- |
| 5 | Sign in. Open a shift by counting the pieces of each bill and coin. Read the room calendar |
| 8 | Book a walk-in guest, **Save and check in**, then **Take payment** on the bill that opens |
| 5 | A guest with a senior or PWD ID: guests sharing the room, how many are seniors, the ID number and the name on it |
| 4 | **Add charge**. Then open the charge and **Void** it: a clerk needs a supervisor for that, who types his or her own sign-in name and password in the same window |
| 5 | **Check out**, count and close the shift, print the daily cash report |
| 3 | Turn on flight mode, take one more payment, look at the words **No internet, 1 waiting**, turn it off again and see it go |

Do the practice before the set-up shift, or on the practice copy in the README, so it does not mix with the first day.

### Print

- The shift checklist below: one for each shift.
- The daily comparison sheet below: seven, plus two spare.
- The paper note below, for the day the computer itself fails: ten.
- The page "Who to tell", with the names filled in: one for the desk.
- One large envelope marked "Pilot. Do not open before the last day."

Print one bill and one daily cash report too, and look at the foot of each. It must say **Not an official receipt**. If a page does not, stop
and tell the pilot contact.

### Look after guest details

- Enter only what the hotel already asks for.
- Do not send photos of IDs or guest lists by chat.
- Each person uses his or her own sign-in. Sign out when you leave the desk, after the device says **Everything is sent**.
- Every phone and tablet has a screen lock. One person for each phone is best. The README says why.
- Keep printed pages in a locked drawer.

## Shift checklist

Date: ____________ Shift: ____________ Name: ____________________

**Start**

- [ ] Count the drawer with the present method.
- [ ] Sign in to the suite with your own name. The bottom of the screen says **Connected** and **Everything is sent**.
- [ ] **Hotel, Shift**: type how many pieces there are of each bill and coin. The total must be your own count. **Drawer** is
      "Front desk", the same name in every shift. Press **Open the shift**.
- [ ] The shift is in your own name. What you take goes into your own drawer, and only you or a supervisor can close it. If it says that somebody else has
      a shift open with this drawer, that person closes first.
- [ ] **Front desk**: compare today's arrivals and departures with your present list.

**For each guest: present method first, then the suite**

- [ ] New booking: **New booking**. Choose the same room.
- [ ] Arrival: open the booking, **Check in**. If the guest came on another day than booked, **Change dates** first.
- [ ] Senior or PWD: choose it under **Does a discount apply?**, then how many share, how many are entitled, and each ID.
- [ ] Extra bed, food or service: **Add charge**.
- [ ] Money received: **Take payment**. The exact amount you really took, and how it was paid. For a deposit, **Take deposit**.
- [ ] A deposit is held: **Use the deposit** on the bill before taking more money.
- [ ] Money given back: open the payment, **Give a refund**. A supervisor signs in the same window.
- [ ] Registered invoice: issue it as you always do. A print of the suite never takes its place.
- [ ] Departure: **Check out**. If the guest leaves early, the suite asks for the new leaving date first.

**If the suite shows a different amount to pay**

- [ ] Charge the guest the amount from the present method.
- [ ] Enter in the suite the money you really took.
- [ ] Write the booking number and both amounts on the comparison sheet.
- [ ] If something is left to pay, **Check out** asks **Why may the guest leave with this unsettled?** Write "pilot difference". The
      supervisor types his or her sign-in name and password in the same window. You stay signed in, and both names are kept.
- [ ] A supervisor who works at the desk opens a shift too. Without one, or while others have a shift open, the suite asks **Into which drawer?**

**If you made a typing mistake in the suite**

- [ ] Open the wrong line. **Correct it** or **Void**, with the reason. A supervisor signs in the same window.

**End**

- [ ] Every guest from this shift is in the suite. No paper notes are left over.
- [ ] Every phone and computer says **Everything is sent**.
- [ ] Count the drawer once. Write the count on the comparison sheet.
- [ ] Fill in the "Our own" column from the present method. Do this **before** you look at any total in the suite.
- [ ] **Shift**, **Count and close the shift**: type the same count, and the card, cheque and e-wallet slips. If it is over or short, it asks for a
      note: write "pilot". Press **Close the shift**.
- [ ] **Reports, Hotel day**, **Print**, **Full page**.

## Compare the daily cash report

The supervisor does this once a day, after the last shift. It takes about ten minutes.

1. Take your own totals from the present method and write them in the "Our own" column **first**. Use a pen.
2. Then open **Reports, Hotel day** in the suite and print it. The paper is titled "Daily cash report". Copy its totals to the "Suite" column. The
   table under the next sheet says where each one is.
3. Write the difference for each row: suite less our own.
4. For each difference, write a reason code. If you do not know the reason, write "?".
5. Clip the report behind the sheet. Put both in the envelope.

**Do not show us your own totals, or the differences, before the last day.** If we saw them, we might change the program to fit them, and
the test would prove nothing. During the week, tell us only when something does not work.

On the last day the hotel opens the envelope and we go through the sheets together.

There is only one real drawer. Count it once and use the same count on both sides.

**More than one shift in a day.** Use **Whole day** for every row. Row 1 is then the cash of the first shift of each drawer. Cash that one shift hands
to the next in the same drawer counts once. If the next shift opens with less or more than was counted, the report shows the difference as
"Taken out between shifts" or "Put in between shifts", for example cash that went to the bank. Give the drawer the same name in every shift,
or the suite takes it for a second drawer.

## Daily comparison sheet

Date: ____________ Filled in by: ____________________ Checked by: ____________________

Shifts today: ______ "Our own" column filled in before the suite's report was printed: yes / no

| Row | Total for the day | Our own | Suite | Difference | Reason |
| ---: | :--- | ---: | ---: | ---: | :--- |
| 1 | Opening cash | | | | |
| 2 | Cash received | | | | |
| 3 | Card received | | | | |
| 4 | E-wallet and bank transfer received | | | | |
| 5 | Cheques received | | | | |
| 6 | Deposits taken (already in rows 2 to 5) | | | | |
| 7 | Deposits used for a bill | | | | |
| 8 | Deposits returned | | | | |
| 9 | Refunds | | | | |
| 10 | Cash that should be in the drawer | | | | |
| 11 | Cash counted | | | | |
| 12 | Over or short | | | | |
| 13 | Room charges | | | | |
| 14 | Food, extra bed and other charges | | | | |
| 15 | Senior and PWD discounts | | | | |
| 16 | Other discounts | | | | |
| 17 | VAT | | | | |
| 18 | Service charge | | | | |
| 19 | Rooms occupied | | | | |
| 20 | Arrivals | | | | |
| 21 | Departures | | | | |

**Where the suite shows them**, on the screen **Reports, Hotel day**:

| Rows | Where |
| :--- | :--- |
| 1, 2, 10, 11, 12 | **Cash in the drawer**. Rows 11 and 12 appear when every shift is closed |
| 3, 4, 5 | **Money by means**, the column **Received** |
| 6, 7, 8, 9 | The figures at the top: **Deposits taken**, with the used and returned ones under it, and **Refunds** |
| 13, 14 | **Charges by kind**, the column **Amount**: the room, then all the others together |
| 15, 16 | **Charges by kind**, the discount columns |
| 17, 18 | **VAT and discounts**. A hotel that is not registered for VAT sees **Charges and discounts**, without a VAT row |
| 19, 20, 21 | **Rooms and guests** |

If your present method does not give a total, write "none". Do not work it out from the suite.

**Reason codes.** A: typing mistake. B: not entered yet. C: discount worked out differently. D: tax or service charge worked out
differently. E: rounding, a few centavos. F: money for nights before the pilot, not in the suite. G: a charge or payment the suite has no place for. ?: not known.

| Booking number | Our own amount | Suite amount | What happened |
| :--- | ---: | ---: | :--- |
| | | | |
| | | | |
| | | | |
| | | | |

## When something fails

Nothing changes for the guest. The present method goes on.

**The internet is gone, or the suite's computer cannot be reached**

1. Keep working on the same phone or computer. The bottom of the screen says **No internet** and how many entries are waiting. Bookings, charges,
   payments and check-outs are kept there and sent by themselves, in order, when it is back.
2. Do not clear the browser, do not remove the app, and do not sign out while something waits. Reloading the page is safe.
3. Some things need the connection: a supervisor's approval, and anything the screen says so about. Write those on the paper note.
4. A booking made meanwhile has its number later. Use the guest's name until then.
5. Use one device for the desk while it lasts. Two devices without internet do not see each other's bookings and could give away the same room. The
   suite finds that when they are back, and one entry is then **Not accepted**.

**Not saved yet**: the suite's computer is slow. The entry is kept and sent again by itself, which can take ten minutes. **Do not enter it a second time.**

**Not accepted**: press it. Each entry says why. Correct the cause and send it again, or print it, take it out, write why and type it again. Write it on the comparison sheet.

**The phone, tablet or desk computer fails**

1. Sign in on another device. Everything that was sent is there.
2. What was still waiting on the broken one is not. Look at the last bookings and payments, and enter what is missing from the present method. If the first
   device comes back to life, look at it before it sends: take out what you entered again.

**No power, or the suite's computer fails**

1. Devices that still have a charge go on as without internet. Otherwise use the paper note.
2. When the power is back, start the suite's computer. The suite starts with it. Give it a few minutes.
3. An open shift is still open. Do not open a second one for the same drawer. Check the last booking and the last payment, then enter the paper notes in order.
4. If the computer does not come back, use the present method and call the installer. See "Get the data back" below.

**If the shift ends before it is fixed**

1. Count the drawer and write the count on the comparison sheet.
2. Leave the shift in the suite open. Enter the paper notes and close it when the suite works again.
3. The next shift starts in the suite only after that. Until then it uses paper notes. If the clerk has gone home, a supervisor closes it: **Shift**, **Other open shifts**.
4. Write "no connection" or "no power", with the times, on the comparison sheet.

**Paper note**

| Time | Guest | Room | What: booking, check-in, charge, payment, refund, check-out | Amount | Paid by | ID number, if a discount | Entered in the suite (initials) |
| :--- | :--- | :--- | :--- | ---: | :--- | :--- | :--- |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |
| | | | | | | | |

## Backups

The suite saves its whole database every night at 2 on its own computer, if that computer is on, and keeps 30 days. That does not help when the
computer is stolen or breaks, so somebody has two small jobs. Commands are typed in the `deploy` folder.

- **On the first morning**, look that last night's backup is there: `./restore.sh` lists them. It changes nothing.
- **Every day of the pilot**, copy them to a USB stick, and keep the stick in a locked drawer away from the computer:

  ```bash
  docker compose --env-file settings.txt cp db-backup:/backups /media/usb/suite-backups
  ```

- Keep a copy of `settings.txt` with the stick. A new computer needs it.

**Get the data back**

1. Tell the desk to use paper. On each device, let what waits be sent first if the suite still answers.
2. On a new computer, install the suite as in the README, with the old `settings.txt`. Stop before step 3, the setup tool.
3. In the `deploy` folder: `./restore.sh /media/usb/suite-backups/` and the name of the last file. It asks before it replaces anything.
4. Sign in, open the room calendar, and compare it with your present list. What was entered after that backup is not there: enter it from the present method.

## How to stop

The hotel may stop at any time, for any reason. Nobody needs our permission.

Stop at once if:

- the desk is too busy and guests are waiting because of the suite;
- a guest was charged a wrong amount because someone followed the suite;
- the suite was used in place of a registered invoice;
- guest details may have been seen by someone who should not see them.

To stop:

1. Tell the shift: "We stop using the suite now." Write the time on the comparison sheet.
2. Go on with the present method. It has every booking and every payment, so there is nothing to copy back.
3. Print the last daily cash report, if the suite still works. Put it in the envelope.
4. Tell the pilot contact.
5. Take your data with you, as below. Then decide with the pilot contact whether the entries are kept or deleted, and by which date.

**Take the data along.** Send what still waits on every device first. In the `deploy` folder of the suite's computer:

```bash
node ../tools/save-copy.mjs ~/hotel-copy
```

It writes one spreadsheet file for each kind of entry: bookings, guests, charges, payments, shifts and the rest, voided ones too. Any spreadsheet
program opens them. They hold names and ID numbers of guests, so keep them where only the owner can open them. It does not need the suite
afterwards.

**Delete the trial.** Only after you have opened the files and seen your bookings in them. This removes the database and the backups on that computer for
good, and there is no way back:

```bash
docker compose --env-file settings.txt down --volumes
```

Then delete the USB copies and the passwords file. On each phone and computer, remove the app from the home screen, clear the browser's data for the suite's
address, and remove the certificate you accepted for it.

## Who to tell

Fill this in before the first day and keep it at the desk.

| What happened | Tell | Name and phone |
| :--- | :--- | :--- |
| I do not know which button to use | The other trained person | |
| A wrong charge or payment I cannot void | The supervisor on duty | |
| I forgot my password | The installer, who makes a new one with the setup tool. A supervisor or the owner cannot | |
| Somebody left, or lost a phone | The installer, the same day. The setup tool locks the sign-in of who left (`--left`), and makes a new password for who lost a phone | |
| The amounts differ | Nobody now. Write it on the sheet | |
| The suite does not open, **Not accepted** stays, or the same message comes twice | The pilot contact. Give the time, the screen and the words of the message, without guest names | |
| A guest complains about a bill | The supervisor, then the owner | |
| Guest details may have been seen by someone else | The owner, at once, then the pilot contact | |
| A question on tax or a discount | The owner, who asks the accountant | |

## The last day

1. Close the last shift and fill in the last sheet.
2. Open the envelope together with the pilot contact.
3. Sort the differences by reason code. Codes C and D go to the accountant, and so does every "?" about tax.
4. Ask the two trained people three things: what was slow, what was confusing, and what they missed.
5. The hotel decides: stop, run one more week, or go on. Until it decides, the present method stays the real one.
