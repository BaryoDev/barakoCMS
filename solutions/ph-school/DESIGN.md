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

## Not claimed

DepEd has not approved this. Tuition records are not official receipts. There is no public LIS
connection, so the system makes files for a person to upload and never signs in to a DepEd site.
