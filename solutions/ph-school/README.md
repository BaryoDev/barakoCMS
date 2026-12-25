# PhSchool

A school system for Philippine private schools, on barakoCMS. In progress, and not approved by DepEd.
See [DESIGN.md](DESIGN.md) for how it is put together.

```bash
dotnet test --project tests/PhSchool.Rules.Tests/PhSchool.Rules.Tests.csproj
```

```bash
dotnet test --project tests/PhSchool.Module.Tests/PhSchool.Module.Tests.csproj
```

The second needs Docker running.

This one takes two made-up schools through the whole of 2027-28: enrolment, fees, a voucher, scores, locked terms,
report cards, a learner who moves, one who leaves and one who comes late, a Summer Remedial Class, awards and the forms.
Every grade in it was worked out by hand, and every balance is compared with a sum that uses nothing of this system.

```bash
dotnet run --project tests/PhSchool.Module.Tests/PhSchool.Module.Tests.csproj -- -class PhSchool.Module.Tests.MadeUpYearTests
```

## Run it on one computer

This starts the whole system on one computer with two made-up schools in it, so you can try it. It is
not ready for real learners. Some grading rules are our reading of the DepEd order and are marked as such in every
answer, and DepEd has not seen it. Please do not type in a real child's details. What a school settles first, and how
it tries one class for one term, is in [docs/first-term.md](docs/first-term.md).

You need Docker Desktop (Windows or Mac) or Docker with the compose plugin (Linux), about 5 GB of
free disk space, and the internet for the first start. In a terminal, go to this folder's `run` folder.

A computer with 8 GB of memory is enough, with 4 GB of it for Docker (Docker Desktop: **Settings**, **Resources**). The program and the
database may each take 1 GB and are stopped and started again when they want more. We tried that with one school of 2,500 learners and
500,000 attendance marks: two voucher checks and an export at once took 600 MB, and a backup, a restore and an update went
through too. With 4 processor cores and 31 people at work in two schools of 520 enrolled learners each, played by a program, saving
40 scores took about 1.3 seconds and a payment under a tenth of a second. When 60 people press Save in the same second they wait up to
13 seconds, and nothing is lost. For a much bigger school put `SCHOOL_MEMORY=2g` and `DATABASE_MEMORY=2g` in a file named `.env` in the `run` folder.

| To do this | Type this |
| --- | --- |
| Start it. The first time takes several minutes. | `docker compose up --build --detach --wait` |
| Watch the two schools being filled, about a minute | `docker compose logs --follow school` (Ctrl+C to leave) |
| See the passwords | `docker compose run --rm passwords` |
| Check that it answers | `docker compose run --rm check` |
| Stop it. Nothing is lost. | `docker compose stop` |

On the first start the sample schools take about half a minute more to fill, and the check waits for that. It signs in to both schools and runs the voucher check. School one has clean records and school
two has one billed learner who was never enrolled, so it should say this.

```
sample-one "errors":0,"warnings":0
sample-two "errors":1,"warnings":0
```

Open http://localhost:8080 in a browser. Type `sample-one` as the short name of the school, a staff name from
"Signing in" below such as `cashier@sample-one.example`, and the "sample staff" password. Each person sees only
the screens of their role: learners and enrolment, payments and fees, classes, scores and grades, report cards,
attendance, vouchers, official forms and school set-up. `admin` also has Staff, and everybody has My account.

The list of everything the server can do is at http://localhost:8080/swagger, on this computer only. If another program uses port
8080, set `SCHOOL_PORT` to another number before you start it. It answers only on this computer. For the other
computers of the office see "More than one computer" below.

Pages meant for paper have a **Print** button: the scores, grades and list of a class, the grades of a section, the
awards, the account of a learner and the vouchers. They fit A4 and long paper, 8.5 x 13 inches. Choose the paper in
the print window. A table with many columns is printed sideways, and each page of a long one says whose it is. A
report card is printed from its Excel file, which is set to A4. For long paper choose that in Excel's print window.

### Signing in

The screens do this for you. A program sends `POST /api/auth/login` with a username and password, and names the
school in an `X-Tenant` header. It sends that header and the token it gets back with every request after it.

- Schools: `sample-one` and `sample-two`.
- Staff: `registrar`, `cashier`, `teacher`, `principal` and `auditor`, each followed by `@` and the
  school, for example `cashier@sample-one.example`. They share the "sample staff" password.
- `admin` looks after the whole computer and can sign in to either school.

Each computer makes its own passwords on the first start. They are kept by Docker and are in no file here.

### Filling an official form

Download the blank from DepEd yourself. It is not part of this system. The registrar chooses it under Official
forms, checks it and downloads the filled one. A program does the same, signed in as `registrar`:

1. `GET /api/schools/forms` lists the forms this version can fill, what each needs, and where its blank comes from.
2. `GET /api/contents?contentType=section` gives the id of a section, or use `learner` for SF10.
3. Send the blank file itself as the body, for example

```
curl -H "X-Tenant: sample-one" -H "Authorization: Bearer $TOKEN" --data-binary @sf5.xlsx -o filled.xlsx \
  -H "Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" \
  "http://localhost:8080/api/schools/forms/sf5/fill?sectionId=SECTION-ID"
```

| Form | Say after `?` |
| --- | --- |
| `sf5`, `sf5k`, `sf1-shs`, `sf3-shs`, `sf5a-shs`, `sf1-school`, `sf3-school` | `sectionId` |
| `sf5b-shs` | `sectionId` of a section of Grade 12 |
| `sf2-shs`, `sf2-school` | `sectionId` and `month`, such as `2027-07` |
| `sf8` | `sectionId`. With `asOf`, only measurings up to that day are used |
| `sf6` | `schoolYear`, such as `2027`. It has six grade levels: add `gradeLevel=1` for Grades 1 to 6 or `gradeLevel=7` for Grades 7 to 12 |
| `sf4-shs`, `sf4-school` | `schoolYear` and `month` |
| `sf6-shs`, `sf7-shs`, `sf7-school` | `schoolYear` |
| `sf10-es`, `sf10-jhs`, `sf10-shs`, `sf10-sshs-2026`, `beef` | `learnerId` |
| `lis-private-2015` | `sectionId`, or `schoolYear` for the whole school |

Send the same to `check` instead of `fill` first. It says what stays empty and why, what does not fit, where the
copy was changed because a cell of the official file is too narrow, and what to know before you print. The blank is
not kept, and a file larger than 2 MB is refused. Only the exact file DepEd issued is taken. If you open it and save
it, it is another file, and the answer says where to download it again.

The forms that end in `-school` are sheets of our own for Kindergarten to Grade 10. Nobody has found the official
blanks of these, and each page says so. Send no file for them. Ask your division office whether it takes them.

SF5, SF6 and SF10 show the numbers of the report card and nothing else, so only locked terms count and there is no
general average before the last one is locked. A learner who has the Summer Remedial Class to take, or whose year is
not settled, is in no count, and the answer says how many there are. The tables that sort learners by their average
stay empty, because these forms print the levels of an older DepEd order.

The senior high school forms ask about two semesters. A term is not a semester, so those boxes stay empty. SF5A and
SF6 get the status after the school year: Regular when every subject is passed. SF5B lists who passed Grade 11 and
Grade 12 in this school, and says how many passed Grade 12 but have no passed Grade 11 on record here. Add those by
hand. On both SF10 forms the final grades come from the quarters by a formula, so no grade and no subject is written.
`sf10-sshs-2026` gets the learner, and the school, section, school year and adviser of each year. `sf10-shs`, the form
of the older curriculum, gets the learner only. Type the track and strand of a section once in School set-up, and every form
that asks for it gets it, except SF4 and SF10.

Books, staff records, the hours of a class, religion, ethnic group and learning modality are not kept in this version.
SF1, SF3 and SF7 leave those cells empty for you to write in.

On SF2 an empty box means present. `N` marks a class day on which the learner was not in the section. That mark is
ours, because the form names none. A learner who moved to another section is on the SF2 of both, with the days in each.

SF8 needs the weight and height of each learner, in a `health-record`. That is sensitive personal data about a
child. Only the registrar and the `School Health Officer` role can enter it, no list or search shows it, and
`GET /api/schools/learners/{id}/health` is the one place to read it.

### Finding learners and names

| To do this | Request |
| --- | --- |
| List the enrolments of a year, a page at a time, with how many there are of each status and in each section | `GET /api/schools/enrolments?schoolYear=2027&status=Enrolled&page=1` |
| Find a learner by name or LRN | `POST /api/schools/learners/search` |
| Put names to the ids in grants and billing lines | `GET /api/schools/learners/names?ids=`, with up to 100 ids of learners or enrolments |

A teacher finds only the learners they teach or advise, and has no list of everybody.
When two learners have one name, `tellApart` says the birth date to whoever may see it, and the section to others.

### Before you type learners in the LIS

`GET /api/schools/lis/check?sectionId=SECTION-ID`, or `?schoolYear=2027` for the whole school, says which learner has
something missing or wrong for the LIS, and what to do. It asks for the mother's maiden name on the learner, the
guardian with the relationship, and `FirstAttendance` on the enrolment, the first day the learner was present. It
signs in to nothing and sends nothing. The LIS can still refuse a learner it did not mention.

To run the tests with the real blanks too, put them in a folder and set `PHSCHOOL_BLANKS` to it. Without that
those tests are skipped.

### Recording a tuition increase

As `principal`, enter one `tuition-increase` for the year and a `tuition-increase-use` for each thing its money
was spent on. `GET /api/schools/tuition-increase?schoolYear=2027` then says what RA 12327 Sec. 4 asks for and is
missing. It stops nothing.

### Grades and report cards

The server works out every grade from the scores. No request can say what a grade is. A grade that cannot be
worked out is empty, with the reason beside it.

| To do this | Who | Request |
| --- | --- | --- |
| Save scores | teacher of the class | `PUT /api/schools/classes/{id}/scores` |
| See the grades of a class, with the steps | teacher, adviser, registrar, principal, auditor | `GET /api/schools/classes/{id}/grades?termId=` |
| Fill the class screen: items, scores, excuses and ratings with their ids | teacher of the class, registrar, principal, auditor | `GET /api/schools/classes/{id}/records?termId=` |
| See every learning area of a section | the same | `GET /api/schools/sections/{id}/grades?termId=` |
| See the attendance marks of a section, 62 days at most | adviser, registrar, principal | `GET /api/schools/sections/{id}/attendance?from=2027-07-01&to=2027-07-31` |
| Lock a term of a class | teacher of the class | `POST /api/schools/classes/{id}/terms/{termId}/lock` |
| Open it again, with a reason | principal | `POST /api/schools/classes/{id}/terms/{termId}/reopening` |
| Take back a score or a rating | teacher of the class | `POST /api/schools/scores/{id}/clear`, also `ratings` and `year-end-ratings` |
| Look at a card before it goes out | adviser, registrar, principal, auditor | `GET /api/schools/enrolments/{id}/report-card?throughTerm=1` |
| Issue a card | registrar | `POST /api/schools/enrolments/{id}/report-cards` |
| See the cards issued, and what differs now | registrar, principal, auditor | `GET /api/schools/enrolments/{id}/report-cards` |
| See the awards, and who is not decided | registrar, principal | `GET /api/schools/awards?schoolYear=2027&gradeLevel=7` |

An issued card is kept as it was given out. A correction later does not change it. It shows as a difference, and
the next card gets the next version. An unpaid account never stops a card. The answer says what the law lets the
school withhold.

What we assumed, until the school or DepEd says otherwise:

- Attendance of a term closes when every class of the section has locked that term.
- A term that was locked with a grade counts wherever the learner is now. For a term that was not locked before the
  learner moved, the school head says in a `moved-term-decision` whose scores count, and until then there is no grade.
- The attendance on a card is empty until every class day of the term has a mark. A learner who came or left within a
  term has fewer marks than class days, so that line stays empty and the answer says so.
- Locking a term keeps its grades as they are at that moment, with the steps. If the records behind one change later,
  the grade stays and staff see what they would give now. Reopening the term uses them.
- Every grade on a card comes from a locked term. A card can go out with blanks for terms that are still open, and the
  answer says which class has not locked. No average, promotion or award comes from an open term.
- A learner moves to another section on a day of the school year. Until `EnrolmentOpensOn` and `EndsOn` are set, that
  is any day from January of the year it starts to July of the year it ends.
- A learner with one or two failed learning areas goes to the Summer Remedial Class. The registrar enters its mark in
  a `remedial-mark`.
- The school head enters `head-decision` for absences, for retention from Kindergarten to Grade 2, and where the
  grades leave the promotion open. `award-clearance` says whether a learner has a derogatory record. Without one
  the award is not decided.
- Decisions of the head and remedial marks are dated from the first day of the school year to 31 August after it, and
  never in the future. 31 August is our reading of when remedial classes are over.
- A learner who is retained or gets no credit is on no award list, and the list says why.

What we assumed about payments:

- One entry in an account is at most 100,000,000 pesos. More is taken as a digit too many.
- A refund is not dated before the money it gives back was paid.
- Two receipt numbers are the same when only capital letters, spaces, kinds of dash or invisible characters differ.
  Numbers that start with `PAY-` are the system's own, so nobody types one it did not give.

At a grade level that has ratings, a grade from another school is entered as a rating in `Code`, not as a number.

A learner who moved before is moved again with the section and `MovedOn`, the first day there. Putting an older version
of the enrolment back does not undo a move.

What a programme paid for a billing line that is already `paid` changes only with a `CorrectionReason` in the same
save. `ReceivedBefore` then says what it was, who changed it and why.

An excuse, a grade from another school, a decision of the school head and a remedial mark are cancelled with `Cancelled`
and, if you want to say why, `CancelReason`. The entry stays, and counts for nothing.

A completed enrolment that was a mistake is taken back with
`POST /api/schools/enrolments/{id}/undo-completion` and a reason.

### Settings of a school year

On the `school-year` entry, `EnrolmentOpensOn` and `EndsOn` are the days between which a learner may enrol or
leave. Until both are set, each step is flagged. `WithdrawnSubsidyDueDays` or `WithdrawnSubsidyDueOn`, one of
them, says when a family pays what a withdrawn subsidy puts back on it. Until then the statement says the due
date is not decided.

### More than one computer

As it comes, nobody else in the office can open the system. This adds a small web server, Caddy, that lets the
other computers in over HTTPS, so nobody on the network can read along. It is off until you turn it on.

**Never open it to the internet this way.** Do not forward a port of the router to it. It refuses addresses that are not from
a private network, but that is a second lock and no reason to try. Use a network for the office only, and not the Wi-Fi of the learners.

1. Give the computer that runs the system an address that never changes. The settings of the router call this a
   reserved address. In this example it is `192.168.1.10`.
2. In the `run` folder make a file named `.env` with these two lines. Notepad adds `.txt` to the name unless you
   choose "All files" when you save.

   ```
   SCHOOL_ADDRESS=192.168.1.10
   COMPOSE_PROFILES=office
   ```

3. Start it again with the first command. When the firewall of the computer asks, allow port 443 for the private network only.
4. Take out the certificate, and carry it to the other computers on a USB stick:
   `docker compose cp office:/data/caddy/pki/authorities/local/root.crt ./school-certificate.crt`
5. Put it on each other computer, once, as in the table.
6. Close the browser there, open it again, and go to `https://192.168.1.10`. If the browser warns, stop. Do not click past it.

| On | Do this |
| --- | --- |
| Windows, for Edge and Chrome | Double-click the file, **Install Certificate**, **Local Machine**, **Place all certificates in the following store**, **Trusted Root Certification Authorities** |
| Mac, for Safari and Chrome | Double-click the file, find "Caddy Local Authority" in Keychain Access, open it, and under **Trust** choose **Always Trust** |
| Firefox | **Settings**, **Privacy & Security**, **View Certificates**, **Authorities**, **Import**, and tick that it may identify websites |

Good to know:

- Instead of an address you can give a name such as `school.office.lan`, if every computer in the office finds it. It is one or the
  other: only what stands in `SCHOOL_ADDRESS` is answered. After a change start it again. The certificate on the computers stays good.
- On the computer that runs the system, go on with http://localhost:8080. Others cannot reach that one, and nothing answers them without HTTPS.
- Whoever holds this computer, or a copy of Docker's `office-certificate` volume, can pretend to be any website to the
  computers that have the certificate. So lock the room, and take the certificate off the other computers when the trial is over.
- `docker compose down --volumes` deletes the certificate too. After that each computer needs the new one.
- On Linux each computer has its own limit of sign-ins and requests, so a busy one does not lock out the others. With
  Docker Desktop, and with Docker without root, all of them look like one computer and share the limits. Then read the last lines of this page.
- It uses the addresses `10.87.52.0` to `10.87.52.15` inside the computer. If your network uses them already, set `OFFICE_RANGE` and
  `OFFICE_SERVER` in the same file to others, such as `10.99.1.0/28` and `10.99.1.14`.

To turn it off, type `docker compose rm --stop --force office`, delete the two lines, and start it with the first command.

What we tried: on Linux, with containers as the other computers and a browser that has the certificate. `bash office/try.sh` in the
`run` folder does it again. We did not try Docker Desktop, a real office network, or the steps for Windows, Mac and Firefox in the table.

### What families owe

`GET /api/schools/balances?schoolYear=2027` lists the families of a school year with what was charged, the discounts
and vouchers, what they paid, what they still owe, and for how long. `section=` gives one section, `asOf=` another
day than today, and `page=` and `pageSize=` a page. The cashier, the principal and the auditor can read it, as they
can a statement. The most overdue come first, and `totals` is of all of them and not of the page.
On the screens it is the tab **Balances**, which also prints the whole list.

- Every amount is the one on that learner's statement, and the totals are their sum to the centavo.
- What is overdue is split into 1 to 30, 31 to 60, 61 to 90 and more than 90 days. These ages are our own choice, not
  a rule of DepEd or anyone else. An amount due today is not overdue yet.
- `balance` is `notDue`, the four ages and `dueDateNotDecided` together, less `credit`, which is money paid ahead.
- A balance of earlier years is told in `fromEarlierYears` and is not in the balance. A family that is not enrolled in
  the year asked for is not in the list: ask for the year they were in.
- A learner who left and came back is one account, in the section they are in now.
- If the ledger of one learner breaks a rule, the answer names the entry and gives no total, since it would be wrong.

### A learner who left and came back in the same year

Charging the fees of a grade level passes over such a learner, charges the others, and says why in `notDone`. **How much
of the first stay still counts is an open question for the school.** Until it is answered the system takes the most
careful way: it charges nothing twice by itself, and a person decides. The cashier voids what no longer counts, posts what is
owed as an "extra charge" on the new enrolment, and charges the fees again, which then takes the learner to the next step.

### A learner moved to another grade after being charged

Changing the grade level of an enrolment does not touch the account. When the fees of the new grade level are charged, the
learner is charged like the others and then has the fees of both. **Which of the first fees still count is an open question
for the school**, so the system voids nothing by itself. Our assumption is that a person decides. Until no fee of the other
grade level stands, the answer to charging names the learner in `chargedForAnotherGrade`, the Charge fees screen shows it, and
the list of balances has the other grade levels in `alsoChargedForGrades`. The cashier voids what no longer applies, on the
account.

### Backing up and restoring

In the `run` folder, while people go on working:

```
docker compose run --rm backup
```

This makes one file in `run/backups`, such as `school-2027-06-14-170000.tar`. It holds every record **and the
passwords**, because without them nobody can sign in as `admin` on another computer, and a second step at sign-in would
stop working. The file is not encrypted. Whoever has it can read every child's record, so copy it to a USB drive or
disk that is locked or encrypted, keep that away from this computer, and do not send it by email or chat.

When the disk has no room for it, or somebody stops it, it says "So there is no new backup" and leaves nothing behind. What a power cut
leaves is deleted by the next backup.

**On a new computer:**

1. Install Docker, and copy this whole project folder there, in the same version or a newer one. An older one refuses the backup
   and says so, because it could read the records wrongly.
2. Put the backup file in `run/backups`.
3. In the `run` folder, before starting anything else, put it back with the name of your file:
   `docker compose run --rm restore school-2027-06-14-170000.tar`
4. If your school runs without the made-up schools, set `SAMPLE_SCHOOLS` to `false` as on the old computer. The restore
   says so when it matters.
5. Start it: `docker compose up --build --detach --wait`

**How to see that it worked.** The restore counts the rows of every table and says that they are as many as when the
backup was made. If they are not, it stops and changes nothing. Then sign in as `admin` with the password that
`docker compose run --rm passwords` shows, which is the one of the old computer, and look up a learner and a statement you
know. With the made-up schools in it, `docker compose run --rm check` says the same as before. Do this once in a while
with a real backup: one that nobody has tried is only a hope.

**When it stops.** Read what it says before you delete anything. "Damaged" is said only when the file does not agree with its own
checksums: try another copy. "Not enough room" means that the backup is good and the disk is full, and it says how much is needed.
With Docker Desktop that is the disk of Docker, which has a limit of its own in its settings. After a power cut or a kill, start the
school or type the same restore again. What was begun is then either finished, with the records and the passwords of the backup,
or taken away, and it is never half of each.

**On a computer that already has a school**, the restore refuses. To throw away what is there and put the backup in its
place, make a backup of today first, and then:

```
docker compose stop school
docker compose run --rm restore school-2027-06-14-170000.tar --replace
docker compose up --detach --wait
```

### Updating

To a newer version of this system, in this order. Do it when nobody is working.

1. **Back up first**, with the version you have: `docker compose run --rm backup`. Copy the file to another disk. This is the only way
   back: once the new version has started, the old one can no longer open the school.
2. Get the new version of the whole project folder and put it in the place of the old one. Keep the old one for now, and copy your
   `.env` file and the `backups` folder from its `run` folder into the new one.
3. Start it in the `run` folder with the same command as always: `docker compose up --build --detach --wait`

It stops the old one, brings the database up to date and starts the new one. With many records this takes some minutes, and the disk
needs room for a second copy of them. Nothing you typed in is changed. To see what was done:
`docker compose logs database-updated`

**If it says `database-updated` did not complete**, or the power went out, nothing is lost and nothing is half done. Type the same
command again. If it stops again, the last lines of that log say why, such as a full disk.

**To go back**, in the `run` folder of the old one type `docker compose stop school`, restore the backup of step 1 with `--replace`, and
start it. What was typed in since then is not in it.

A backup of an older version can be restored into a newer one. The first start then brings it up to date in the same way.

As it starts it gives every school the record types and fields the new version needs. It never changes or removes what is there, but for a
field that has to become optional and rules, such as one attendance mark for a learner and day, that now hold in a quicker way
(`rulesTakenOver`). The log says what each school got, and which school was not brought up to date.
A school role gets each new field to read once. A field you took away from a role stays away.
To see why a school was not brought up to date, sign in there as `admin` and press Staff, "Add what this version needs",
which does the same and says in full what it added and what it left. Without the screens it is `POST /api/schools/setup`.

A term that was locked by a version that kept no grades still changed with its records. The first start after the update
keeps its grades once, as the records give them on that day, and the log names every such term (`gradesKept` in the
answer of `POST /api/schools/setup`). What the grades were on the day of the lock is not known any more, so compare them
with the cards you issued.

The first start after an update may also make database indexes, which takes longer when there are many records. The log says so.

### Erasing a record

Only the `admin` of the whole computer can erase, with `DELETE /api/contents/{id}/erase`, and it cannot be undone. A
record is refused while anything else names it, and the answer says what does. These stay in any case: an entry in an
account, a billing line that was sent, a grant that was active, the due dates of an account that has entries, attendance
of a closed term, and whatever is behind a locked term, also when the grade was locked in the section a learner moved to.
When somebody erases a record while somebody else saves one that names it, one of the two is refused. A mistake in one of those is corrected the way its screen says.

So a learner who only applied can be erased, last of all after their guardian, papers and application. A learner with
charges or in a locked term cannot. What a school has to keep and for how long, and what it answers a family that asks
for erasure, is for its lawyer. This system decides none of it and has no way to take only a name out. The registrar
can empty the fields of a learner that are not required, but the history of the entry, the report cards already issued
and your backups keep what was there.

A locked term keeps, for each learner of the class, more than ids: the grade or rating with its steps, what the teacher
wrote with a rating, why there was no grade, the section they came from, the other school that gave a grade, and the
reason of a decision of the school head. It holds no name, LRN or birth date.

### A school of your own

Set `SAMPLE_SCHOOLS` to `false` before the first start to leave the made-up schools out. Then open the page and:

1. Sign in as `admin` with the short name you want for the school, such as `kunwari-school`. It says that there is
   no such school yet. Type its full name and press "Make this school".
2. Under Staff, press "Add a person" for each person, with a role and a first password. They change it under My account.

A program does the same with `POST /api/tenants` (a `handle` and a `name`), `POST /api/schools/setup` with the new
short name in `X-Tenant`, `POST /api/tenants/members` (an `email` and `roleIds` from `GET /api/tenants/members/roles`)
and `POST /api/users/{id}/password`.

### One person taking both steps

barakoCMS does not let the person who made an entry also move it to its next step, so that two people
see it. A small school often has one registrar, who enters an application and later enrols the same
learner, and with that rule they would be stopped. So this setup turns the rule off for enrolments, in
`Lifecycle:AllowSelfTransition` in `run/PhSchool.Run/school.json`.

What you give up: one registrar can apply, enrol, transfer out or drop a learner with nobody else looking.
What stays: the role is still needed, the fees, papers and free seats are still checked, a reason is
still asked for, and who did it and when is still recorded.

If two people share the work, set the steps that need a second person to `false` and start it again with
the first command. `Enrol` and `CancelEnrolment` are the two that change who is counted as enrolled.

Sign-in is also looser than usual, 60 tries in 15 minutes instead of 5, because everyone in one office can
look like the same computer to it. That is `RateLimiting:Auth` in the same file.

A school with more than about 50 staff who sign in at about the same time should raise it, or some of them are
told to wait. In `run/PhSchool.Run/school.json`, set `RateLimiting:Auth:PermitLimit` to 200, and add
`RateLimiting:Refresh` with a `PermitLimit` of 200 and a `WindowSeconds` of 900, since each open page renews its
sign-in about every 15 minutes. Then start it again with the first command.
