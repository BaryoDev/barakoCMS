# One class for one term

This is for a small school that wants to try the system with one class for one term, next to its own records.
Your own records stay the real ones all that time. Nothing here replaces them.

Words in **bold** stand on the screen like that. Some buttons say more, such as "Save 15 scores" or "Lock the first term".

## Settle these before a real learner goes in

We have settled none of these for you. Until each has a name and a date next to it, use made-up learners only.

- [ ] DepEd has not approved this system. The school head knows that and still wants to try it.
- [ ] The school has a privacy officer, and that person has agreed to this trial in writing.
- [ ] A lawyer of the school has read what the law says about keeping data of minors, and what the parents must be told or asked.
- [ ] Everybody who will use it has one role, and the school head has agreed to the list.
- [ ] The computer is in a locked room, its disk is encrypted, and it has a password of its own.
- [ ] A backup was made, and it was put back on another computer. The steps are at the end.
- [ ] The school knows where the backups are kept and who can open them. A backup holds everything about every child.
- [ ] If more than one computer will use it, each of them opens it with HTTPS and without a warning. See the next lines.

As it comes, the system answers only on the computer it runs on. One computer in the office is enough for a trial of one class.
For more, follow "More than one computer" in [the README](../README.md). It takes one setting, and one file on each other
computer. We tried it on Linux with made-up computers and not in a real office, so let the person who looks after your
computers do it, and try it with made-up learners first. Never open it to the internet, and never to the network without HTTPS.

## Have this ready

- The computer, with the system started. The commands are in [the README](../README.md), under "Run it on one computer".
  Before you start it, make a file named `.env` in the `run` folder with the line `SAMPLE_SCHOOLS=false`, or the made-up
  schools are put in too. In Notepad choose "All files" when you save it, or it becomes `.env.txt`.
- The password of `admin`, from `docker compose run --rm passwords`. Write it down and lock it away.
- One section, its adviser, and the subjects with their teachers.
- The first and last day of the school year and of each term, and how many class days each term has.
- The fees of that grade level, and the dates on which families pay.
- For each learner: last name, first name, middle name, sex, birth date, LRN, mother's maiden name, and one guardian
  with the relationship and a phone number.
- One hour with everybody who will use it, with made-up learners.

## Who does what

| Role | Does |
| --- | --- |
| admin | Makes the school, adds people, gives new passwords. Sees everything, so do not use it for daily work. |
| Principal | Sets up the year and the fees. Opens a locked term again. Decides what the rules leave to the school head. |
| Registrar | Adds learners and enrols them. Gives out report cards. Fills official forms. Checks for the LIS and the vouchers. |
| Cashier | Charges the fees and posts payments. Sees no grades. |
| Teacher | Types scores and locks the term of a class. The adviser marks attendance. |
| Auditor | Reads, and changes nothing. |
| Health Officer | Types weight and height. |

One person can have two roles. Give each person their own sign-in, also when two people share a desk.

## Make the school (admin, once)

1. Open the page.
2. Type the short name you want for the school, such as `kunwari-school`. Small letters, numbers and hyphens. It cannot be changed.
3. Type `admin` and its password, and press **Sign in**.
4. It says that there is no school with this name yet. Type the full name.
5. Press **Make this school**.
6. Open **Staff**.
7. Press **Add a person**.
8. Type the e-mail, choose the role and type a first password. Press **Add this person**.
9. Do that for each person. Tell each their password yourself. Nothing is sent to anybody.
10. Each person signs in and presses **My account**.
11. There they type their name, press **Save the name**, and change the password.

## Set up the year (principal)

Do this before anybody adds a learner. Open **School set-up** and go from left to right.

Under **Years and terms**:

1. Press **Add a school year**. Type the year it starts in, the first and the last day, the day on which ages are counted, and the first day of enrolment.
2. Press **Add a term** for each term. Type its number, name, first day and last day.
3. Type the **Class days** of each term too. Without them the attendance on a report card stays blank.
4. Press **Add the grading rules** and choose how the school uses the DepEd order. Ask your division office before you answer any of the other questions there. Left empty, the most likely answer is used and the grades say so.

Under **Sections and classes**:

5. Press **Add a section**. Choose the **Adviser**, or nobody can mark attendance. For Grade 11 and Grade 12 type the **Track and strand** too, since the school forms print it.
6. Press **Add a subject** for each subject.
7. Press **Add a class** for each subject of the section, and choose the teacher. A teacher sees only their own classes.

Under **Fees**:

8. Press **Add a fee** for each fee of the grade level.
9. Look at **Together for one learner**. It must be the total you ask from a family.
10. Press **Add a payment plan**, and then **Add a due date** for each date after the down payment.

Under **School details**:

11. Press **Add the school details**. They are printed on the official forms.

**Papers**, **Voucher programmes** and **Tuition increase** can wait. A paper that blocks a step holds up enrolment until the registrar marks it received, so leave **Papers** empty for a first try.

## Week 1

The registrar adds the learners.

1. Open **Learners** and type the last name in the search box, so nobody is added twice.
2. Press **Add a learner**, fill in the boxes, and press **Add the learner**.
3. On the page of the learner, choose the grade level, the section and where the learner comes from.
4. Press **Save the application**.
5. Press **Add a parent or guardian**, once for each.

The cashier charges the fees.

6. Open **Charge fees**. Choose the grade level, the date and the payment plan.
7. Press **Show what will be charged**. Nothing is charged yet.
8. Look at the amounts, and press **Charge** below the list. A large grade level takes a minute or two. Keep the page open until it says how many are charged.
   If it was closed anyway, do steps 6 and 7 again. Whoever is not in the list is charged already, and nobody is charged twice for the same fee.

The registrar enrols.

9. Open the learner and press **Enrol**. Type the date, choose the section, and press **Enrol the learner**.
10. Press **Set the first day present** and type that day.
11. Open **Official forms**, then **Check for the LIS**, and choose the section.
12. Put right what it calls a mistake. It sends nothing to the LIS. You type the learners there yourself.

Everybody compares the class list with the paper list: the number of learners, and each name.

## Each day

1. The adviser opens **Attendance** and looks at the day.
2. Press **Absent** or **Late** for who was.
3. Press **Mark the others present**.
4. Press **Save**. Nothing is saved before that.

The cashier, for each payment:

1. Open **Payments** and find the learner.
2. Press **Post a payment**. Type the amount, the day and the number on your receipt. A number that begins with PAY- is refused, since the system uses those itself.
3. Press **Post the payment**. Look at what the family owes now.

## Each week

1. A teacher opens **Classes** and then the class.
2. For a quiz, a task or an examination, press **Add an item**. Choose what it **Counts for**, and type the highest possible score.
3. Type the scores below it. Leave a box empty when there is no score yet. An empty box is not a zero.
4. Press **Save**.
5. Open **Term grades** and read what stands there under **Please check** and at each learner.
6. The cashier compares the day's total with the receipts, and looks at **Balances** for what families still have to pay.
7. Somebody makes a backup, on the same day each week.
8. Everybody writes down what was different. See "Compare it with your own records".

## At the end of the term

1. The adviser looks at **Attendance** for days without a mark. Do this first. When every class of a section is locked, its attendance cannot change either.
2. Each teacher opens the class, then **Term grades**, and reads the reasons where a grade is missing.
3. Each teacher compares the grades with their own class record. **How it was worked out** shows the steps.
4. Each teacher presses **Lock** for the term, and then **Yes, lock**. After that no score of the term can change.
5. The registrar opens **Report cards**, chooses the section and opens a learner.
6. Press **Through the first term**.
7. Read **Look at this before it goes out**. A class that is not locked has no grade on the card.
8. Press **Give out this card**. When places are empty, it lists them and asks once more.
9. Press **Save the Excel file** and print it from there. It is set to A4. For long paper choose 8.5 x 13 inches when you print.
10. If you want the grades on paper, press **Print** on the page of the section or of the class. A paper with grades is as private as the screen.

The card says that it is a school layout and not the official SF9. During the trial it does not go to a family. Your own card does.

An unpaid government voucher is never a reason to hold back a card, an examination or enrolment (RA 12327, section 14a).

## At the end of the year

You need this only when you go on for the whole year.

1. Do the steps for the end of a term once more for the last term.
2. The registrar opens **Report cards** and presses **End of the year**. It shows the final grades and the general average.
3. The principal opens a learner, through the last term. Under **Decisions of the school head** they record what the rules leave to them.
4. The registrar types a mark of the remedial class there with **Add a remedial mark**.
   The day of a decision or of a remedial mark is from the first day of the school year to 31 August after it, and never later than today.
5. The principal opens **Awards**, answers whether each learner has a derogatory record, and presses **Save**.
6. The registrar gives out the last card.
7. On the page of each learner, press **Finish the year**, type the last day and press **Mark the year as completed**.

## When something was wrong

Nothing is erased. What was wrong stays on record, and the right entry stands next to it.

| What happened | What to do |
| --- | --- |
| A wrong score, and the term is open | The teacher types the right one over it and presses **Save**. To take a score back, empty the box, save, and say why. |
| A wrong score, and the term is locked | The principal opens the class, **Term grades**, and presses **Open it again** with a reason. The teacher corrects the score and locks the term again. |
| A wrong mark in the attendance | The adviser opens the day, presses the right mark and saves. When every class of the section is locked, the principal opens one of them first. Correct the attendance before that class is locked again. |
| A learner had a good reason to miss a quiz | The principal opens the class and presses **Excuse a learner** under the scores. |
| A payment for the wrong learner, or a wrong amount | The cashier presses **Void** at the entry, says why, and posts it again where it belongs. |
| A fee was charged with a wrong amount | The cashier voids that charge. Then **Add a discount, refund or extra charge**, **Extra charge**, with the right amount. A new amount in **School set-up** does not change what is charged already. |
| A wrong name, birth date or LRN | The registrar opens the learner and presses **Change the details**. |
| A learner in the wrong section | The registrar opens the learner and presses **Move to another section**. The first day in the new section decides whose attendance it is. |
| A learner added twice | The registrar opens the second one and presses **Cancel this** with the reason. When the fees are charged already, the cashier voids them. The name stays in the list, so choose the one that is enrolled. |
| The year was finished for the wrong learner | The registrar opens the learner and presses **It was completed by mistake**. |
| A class was forgotten, and every term of its section is locked | Add it under **School set-up**. The page asks first, because nobody in that section has a general average or can be promoted until the new class has its grades and its terms are locked. |
| The voucher check asks whether twins are one child | Compare their birth certificates. The registrar then presses **Two different children, checked** under the question. |
| The voucher programme paid only a part | The cashier opens the bill under **Vouchers**, **Billings**, and presses **Change** at the learner. Type what came in so far and leave the status as sent. When the rest comes, type the new total and choose Paid. |
| What the voucher programme paid was typed wrong | The cashier opens the bill under **Vouchers**, **Billings**, and presses **Change** at the learner. Type the right amount and the **Reason for the correction**. What stood there before stays under it. |
| A report card was given out with a mistake | Correct the records first. Then give out a new card. It gets the next version number, and the old one stays in the list with what is different. |
| Somebody forgot their password | `admin` opens **Staff** and presses **New password**. |
| Somebody leaves the school | `admin` opens **Staff**, presses **Change**, and chooses No at **Can sign in**, on that same day. |
| The page says that nobody can tell whether something was saved | Press the same button once more. It is not saved twice. |

## Compare it with your own records

Do this each week, and once more after the term is locked.

- **Grades.** Take five learners: the highest, the lowest, one in the middle, one with a missing score and one who came late. Work out their grade the way you always do. Compare each step under **How it was worked out**, not only the grade.
- **Balances.** Take the same five in **Payments**. Compare what the family owes, to the centavo, with your ledger on the same day. **Show it up to** gives an earlier day. The total of the section is in **Balances**.
- **Money of the day.** The payments posted must be the total of the receipts.
- **Attendance.** Compare the days absent and late of each learner for one month.
- **Forms.** Under **Official forms**, choose a form and the empty blank from DepEd, press **Check it**, and then **Fill and download**. Compare it box by box with the one you made yourself. SF5, SF6 and SF10 show grades only for locked terms. The sheets under **Our own sheets, not official forms** need no file from DepEd. Compare them too, and ask your division office before you hand one in.
- **Vouchers.** When your school bills one, open **Vouchers** and **Check**. Compare what it finds with your billing list. Without billing lines it says **Nothing to check yet**, and that is no clean result.

### Write a difference down without a child in it

Use a sheet of paper or a file with these columns, and number each difference.

| Number | Day | Screen | The system says | Our records say | How we worked it out | Who looks at it |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 17 September | Term grades | 84 | 85 | Quiz 3 was given twice | Teacher |

- Write "learner A" and "learner B". The list of who A and B are stays in the school, in a locked drawer.
- Never write a name, an LRN, a birth date, an address, a phone number or a health note.
- Never send a photo of the screen, a filled form, a report card or a backup to anybody outside, also not to us.
- To show a mistake to somebody outside, make it again with a made-up learner in a made-up school.
- A difference can be a mistake in your own records. Write that down too.

Stop the trial and go on with your own records alone when a learner's data went to the wrong person, when balances
differ and nobody finds out why, or when the privacy officer says so.

## Back up, and try the backup

Do this each week and before every update. How to update is in the README under "Updating". Type the commands in a terminal, in the `run` folder. People can go on working.

1. Type `docker compose run --rm backup`. It says **Made backups/** and a name such as `school-2027-06-14-170000.tar`, and how many records are in it.
   "So there is no new backup" means that it stopped. It says why, which is mostly a full disk. Put that right and type it again.
2. Copy that file from `run/backups` to a disk that is encrypted, and lock the disk away from the computer.
   The file is not encrypted by itself. It holds every record of every child and the passwords of the system.
3. Delete older files from `run/backups` once they are on the disk.

Nobody gets a message when a week is forgotten, so give this to one person by name.

### On a new computer

This is what to do when the first computer is broken or stolen. Try it before the first real learner goes in, and once each term.

1. Install Docker on the new computer. Copy the whole project folder there, in the same version or a newer one.
   An older one refuses the backup and says that it "was made by a newer version". The backup is good then, only the folder is too old.
2. Make the `.env` file in the `run` folder again, with `SAMPLE_SCHOOLS=false`. It is not in the backup.
3. Put the backup file in `run/backups` there.
4. In the `run` folder type `docker compose run --rm restore` and, after a space, the name of your file.
5. Read what it says. **Restored** and "every table has as many rows as when it was made" is good. "Nothing was changed" means that it stopped, and why.
   Do not delete the backup then. Unless it says **damaged**, the file is good and something else is wrong, such as a full disk.
   After a power cut, or when somebody stopped it, type the same again, or start the school as in step 6. What was begun is then finished
   or taken away by itself, and the school is never half of the backup.
6. Type `docker compose up --build --detach --wait`. The first time takes several minutes.
7. Open the page and sign in as yourself. Everybody keeps their own password, and `admin` has the one of the old computer. `docker compose run --rm passwords` shows it, unless somebody changed it on the page.
8. Compare the number of learners enrolled, and the balance of one learner, with what you know.

If other computers use the system too, do "More than one computer" in the README again. They need the certificate of the new computer.

After a try, remove it all from the second computer with `docker compose down --volumes`, and delete the backup file there. Never type
this on the computer the school works on. It deletes the school.

Write down the day you tried it and who did it. A backup that nobody opened is only a hope.
