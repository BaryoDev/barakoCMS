# Philippine private school system: design

A school system for Philippine private basic education (kindergarten to Grade 12), built on
barakoCMS for school year 2027-28. It is not part of the core. Core names no business domain, so
everything here lives under `solutions/ph-school/` with its own solution file, and could move to its
own repository without a change.

## Parts

| Folder | What it is | May depend on |
| --- | --- | --- |
| `src/PhSchool.Rules` | Every rule: money, enrolment, grading, forms, voucher checks. Pure C#, no I/O, no clock, no database. | the .NET base library only |
| `src/PhSchool.Module` | The barakoCMS module: content types, roles, hooks, endpoints. It loads entries, calls the rules and returns the answer. It decides nothing itself. | Rules, BarakoCMS.Abstractions, barakoCMS |
| `src/PhSchool.Demo` | The same Rules assembly compiled to WebAssembly, behind a page anyone can try. No server, made-up learners only. | Rules |
| `tools/PhSchool.GradeRunner` | Runs the grading rules on a file of cases, so an outsider can check them. | Rules |
| `tests/PhSchool.Rules.Tests` | Unit and property tests. No Docker. | Rules, GradeRunner |
| `tests/PhSchool.Module.Tests` | Tests on a real barakoCMS host over PostgreSQL. Needs Docker. | Module, BarakoCMS.Testing |

A school is one tenant (D25). Nothing reads across tenants.

## Rules that hold everywhere

1. **Every official rule carries its source.** `RuleSource` names the order, the paragraph, the date
   it takes effect and how sure we are (`RuleStatus`). A value that came from a news story or a
   teacher's site is `SecondarySource`, never `OfficialText`. An amount or percentage that DepEd may
   change is data in a policy record, keyed by school year, not a constant in a method.
2. **Money is centavos.** `Centavos` is a whole number of centavos. No `double` touches money. In
   content entries money is a JSON number of pesos with scale 2 (D17); it converts at the edge and a
   value with more than two decimals is refused.
3. **Records are corrected, not edited.** A posted payment, charge or grade is voided or superseded
   with a reason, and stays readable.
4. **Children's data.** Learner entries are never event sourced (D2). Birth date, address, guardian
   contact, health and LRN are Sensitive, visible only to the roles that need them. Free text from a
   learner's record never enters a log line or an error message.
5. **No guess is silent.** Where a rule is unknown the code returns "not decided" with the reason. It
   does not fall back to a likely value.
6. **Forms are described, not drawn.** A school form is a layout file plus bindings. When the official
   blank arrives, the same bindings fill the official workbook, and a cell by cell comparison says what
   differs.

7. **Saving stays quick as records grow.** Core keeps every entry of every school in one table and checks "one
   entry for each value" by reading all entries of the type. That is fine for sections and not for attendance. For
   types that grow with the learners, `UniqueEntries` checks the rule at every save, with the same answer, and
   `EntryIndexes` makes the database indexes it and the module's reads use. `SpeedTests` measures it with half a million marks.

## Speed

Measured by `SpeedTests` on one shared computer with 4 processors: five schools in one database, each with 100,000 marks, 80,000
scores and 30,000 charges.

| | Before | After |
| --- | --- | --- |
| Save 1 mark | 3.09 s | 0.06 s |
| Save 40 marks in one request | 82.82 s | 0.97 s |
| Save 40 scores in one request | 82.23 s | 1.83 s |
| Take a payment | 0.87 s | 0.08 s |
| Post a charge | 1.14 s | 0.04 s |
| Apply for enrolment | 0.45 s | 0.05 s |
| Enrol | 0.25 s | 0.07 s |
| Grades of a class | 1.57 s | 0.13 s |
| Attendance of a section for a month | 1.60 s | 0.15 s |
| Statement of a learner | 0.25 s | 0.02 s |
| Find a learner by name, by LRN | 0.20 s, 0.15 s | 0.10 s, 0.02 s |
| Voucher check of a year | 1.61 s | 0.80 s |
| Attendance screen, one day | 1.88 s | 0.92 s |
| Scores screen, one page | 1.27 s | 0.64 s |

The time no longer grows with the records. What is left is about 45 small questions for each entry, most of them core's own
(it looks the school up 15 times for one entry), so it depends on how busy the computer is. The numbers above are the best run. In another
run with the same records, while other programs wanted the four processors four to five times over, 40 marks took 3.18 s, 40 scores 5.29 s,
the attendance screen 2.95 s and the list of what 500 families owe 1.04 s. So two seconds is not promised on a busy or slow computer.

The last two rows ask core's own list with a filter, `GET /api/contents?filter[Section][eq]=`. It still reads every entry of the type in
the school, and only core can change that: the filter looks a field up with `jsonb_each` and `lower`, which no index can
serve. An extra condition that names the field, `d.data -> 'Data' ->> 'Section' = ...`, would let it use the index that is there.

```bash
dotnet run --project tests/PhSchool.Module.Tests -- -explicit only -class PhSchool.Module.Tests.SpeedTests
```

## Not claimed

DepEd has not approved this. Tuition records are not official receipts. There is no public LIS
connection, so the system makes files for a person to upload and never signs in to a DepEd site.
