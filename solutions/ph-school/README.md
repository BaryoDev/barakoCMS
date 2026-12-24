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
answer, and DepEd has not seen it. Please do not type in a real child's details.

You need Docker Desktop (Windows or Mac) or Docker with the compose plugin (Linux), about 5 GB of
free disk space, and the internet for the first start. In a terminal, go to this folder's `run` folder.

| To do this | Type this |
| --- | --- |
| Start it. The first time takes several minutes. | `docker compose up --build --detach --wait` |
| Watch the two schools being filled, about a minute | `docker compose logs --follow school` (Ctrl+C to leave) |
| See the passwords | `docker compose run --rm passwords` |
| Check that it answers | `docker compose run --rm check` |
| Stop it. Nothing is lost. | `docker compose stop` |

On the first start the sample schools take about half a minute more to fill. A check before that fails or is
incomplete, so run it again. The check signs in to both schools and runs the voucher check. School one has clean records and school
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
| `sf5`, `sf5k`, `sf1-shs`, `sf3-shs`, `sf1-school`, `sf3-school` | `sectionId` |
| `sf2-shs`, `sf2-school` | `sectionId` and `month`, such as `2027-07` |
| `sf8` | `sectionId`. With `asOf`, only measurings up to that day are used |
| `sf6` | `schoolYear`, such as `2027`. It has six grade levels: add `gradeLevel=1` for Grades 1 to 6 or `gradeLevel=7` for Grades 7 to 12 |
| `sf4-shs`, `sf4-school` | `schoolYear` and `month` |
| `sf7-shs`, `sf7-school` | `schoolYear` |
| `sf10-es`, `sf10-jhs`, `beef` | `learnerId` |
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

### Backing up and restoring

```
docker compose exec postgres pg_dump -U postgres -Fc -f /tmp/school.dump school
docker compose cp postgres:/tmp/school.dump ./school.dump
```

Keep the copy somewhere other than this computer. To put it back, which replaces what is there now:

```
docker compose stop school
docker compose cp ./school.dump postgres:/tmp/school.dump
docker compose exec postgres pg_restore -U postgres -d school --clean --if-exists --single-transaction /tmp/school.dump
docker compose up --detach --wait
```

### Updating

Back up, get the new version of this folder, and start it with the first command again. As it starts it gives
every school the record types and fields the new version needs. It never changes or removes what is there, but for a
field that has to become optional. The log says what each school got, and which school was not brought up to date.
A school role gets each new field to read once. A field you took away from a role stays away.
To see why a school was not brought up to date, sign in there as `admin` and send `POST /api/schools/setup`, which
does the same and answers in full.

### Erasing a record

Only the `admin` of the whole computer can erase, with `DELETE /api/contents/{id}/erase`, and it cannot be undone. A
record is refused while anything else names it, and the answer says what does. These stay in any case: an entry in an
account, a billing line that was sent, a grant that was active, the due dates of an account that has entries, attendance
of a closed term, and whatever is behind a locked term. A mistake in one of those is corrected the way its screen says.

So a learner who only applied can be erased, last of all after their guardian, papers and application. A learner with
charges or in a locked term cannot. What a school has to keep and for how long, and what it answers a family that asks
for erasure, is for its lawyer. This system decides none of it and has no way to take only a name out. The registrar
can empty the fields of a learner that are not required, but the history of the entry, the report cards already issued
and your backups keep what was there.

A locked term keeps, for each learner of the class, more than ids: the grade or rating with its steps, what the teacher
wrote with a rating, why there was no grade, the section they came from, the other school that gave a grade, and the
reason of a decision of the school head. It holds no name, LRN or birth date.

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
