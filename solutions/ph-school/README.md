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

## Run it on one computer

This starts the whole system on one computer with two made-up schools in it, so you can try it. It is
not ready for real learners. Classes, scores, term grades, report cards and awards work, but SF5 and SF10 have no
grades yet, some grading rules are our reading of the DepEd order and are marked as such in every answer, and
DepEd has not seen it. Please do not type in a real child's details.

You need Docker Desktop (Windows or Mac) or Docker with the compose plugin (Linux), about 5 GB of
free disk space, and the internet for the first start. In a terminal, go to this folder's `run` folder.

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
the screens of their role: learners and enrolment, payments and fees, classes and scores, attendance, vouchers,
official forms and school set-up.

The list of everything the server can do is at http://localhost:8080/swagger. If another program uses port
8080, set `SCHOOL_PORT` to another number before you start it. It answers only on this computer. Do not
open it to other computers without a web server with HTTPS in front of it.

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
| `sf5`, `sf5k` | `sectionId` |
| `sf2-shs` | `sectionId` and `month`, such as `2027-07` |
| `sf8` | `sectionId`. With `asOf`, only measurings up to that day are used |
| `sf6` | `schoolYear`, such as `2027` |
| `sf10-es`, `sf10-jhs` | `learnerId` |

Send the same to `check` instead of `fill` first. It says what stays empty and why, and what does not fit.
Grades stay empty on SF5 and SF10 in this version. The blank is not kept, and a file larger than 2 MB is refused. Only the exact
file DepEd issued is taken. If you open it and save it, it is another file, and the answer says where to download it again.

On SF2 an empty box means present. `N` marks a class day on which the learner was not in the section. That mark is
ours, because the form names none. A learner who moved to another section is on the SF2 of both, with the days in each.

SF8 needs the weight and height of each learner, in a `health-record`. That is sensitive personal data about a
child. Only the registrar and the `School Health Officer` role can enter it, no list or search shows it, and
`GET /api/schools/learners/{id}/health` is the one place to read it.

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
| See every learning area of a section | the same | `GET /api/schools/sections/{id}/grades?termId=` |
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

A completed enrolment that was a mistake is taken back with
`POST /api/schools/enrolments/{id}/undo-completion` and a reason.

### Settings of a school year

On the `school-year` entry, `EnrolmentOpensOn` and `EndsOn` are the days between which a learner may enrol or
leave. Until both are set, each step is flagged. `WithdrawnSubsidyDueDays` or `WithdrawnSubsidyDueOn`, one of
them, says when a family pays what a withdrawn subsidy puts back on it. Until then the statement says the due
date is not decided.

### What families owe

`GET /api/schools/balances?schoolYear=2027` lists the families of a school year with what was charged, the discounts
and vouchers, what they paid, what they still owe, and for how long. `section=` gives one section, `asOf=` another
day than today, and `page=` and `pageSize=` a page. The cashier, the principal and the auditor can read it, as they
can a statement. The most overdue come first, and `totals` is of all of them and not of the page.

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

### Backing up and restoring

In the `run` folder, while people go on working:

```
docker compose run --rm backup
```

This makes one file in `run/backups`, such as `school-2027-06-14-170000.tar`. It holds every record **and the
passwords**, because without them nobody can sign in as `admin` on another computer, and a second step at sign-in would
stop working. The file is not encrypted. Whoever has it can read every child's record, so copy it to a USB drive or
disk that is locked or encrypted, keep that away from this computer, and do not send it by email or chat.

**On a new computer:**

1. Install Docker, and copy this whole project folder there, in the same version or a newer one.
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

**On a computer that already has a school**, the restore refuses. To throw away what is there and put the backup in its
place, make a backup of today first, and then:

```
docker compose stop school
docker compose run --rm restore school-2027-06-14-170000.tar --replace
docker compose up --detach --wait
```

### Updating

Back up, get the new version of this folder, and start it with the first command again. Then, signed in
to each school as `admin`, send `POST /api/schools/setup`. It adds the record types and fields the new
version needs, never removes what is there, and answers with what it added and what it left. `rulesTakenOver` names
rules, such as one attendance mark for a learner and day, that now hold in another way. **Until this is sent, saving
stays as slow as before in a school that has many records.**

The first start after an update may also make database indexes, which takes longer when there are many records. The log says so.

### A school of your own

Set `SAMPLE_SCHOOLS` to `false` before the first start to leave the made-up schools out. Then as `admin`:

1. `POST /api/tenants` with a `handle` (the short name for `X-Tenant`) and a `name`.
2. Sign in again with that school in `X-Tenant`, and send `POST /api/schools/setup`.
3. `GET /api/roles` shows the roles. `POST /api/tenants/members` with an `email` and `roleIds` adds a
   person, and `POST /api/users/{id}/password` with a `newPassword` sets their first password.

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

Sign-in is also looser than usual, 60 tries in 15 minutes instead of 5, because everyone in one office
looks like the same computer to it. That is `RateLimiting:Auth` in the same file.
