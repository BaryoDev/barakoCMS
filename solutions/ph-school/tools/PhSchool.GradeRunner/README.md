# Grade runner

Runs the grading rules on a file of cases, so a person outside the project can check them. The rules, their
sources and what is still open are in [docs/grading.md](../../docs/grading.md).

```
dotnet run --project solutions/ph-school/tools/PhSchool.GradeRunner -- cases.json results.json
```

Without the second name the results are printed. The program ends with 0 when it wrote results, even when some
cases failed, and with 2 when the file could not be read as a list of cases.

## The files

```text
{ "cases":   [ { "id", "operation", "schoolYear", "gradeLevel", "input": { } } ] }
{ "results": [ { "id", "ok", "output": { }, "error" } ] }
```

| Field of a case | What it is |
| --- | --- |
| `id` | Anything. It comes back unchanged. |
| `operation` | One of the names below, spelled exactly. |
| `schoolYear` | The year it starts in: `2027`. Also `"2027-2028"`, `"2027-28"` or `"SY 2027-28"`. Known: 2026, 2027, 2028. |
| `gradeLevel` | `0` to `12`. `0` or `"K"` is kindergarten. Only `calendarFacts` works without it. |
| `input` | The fields of the operation. |
| `adoption` | Optional. `{"kind": "asWritten"}` (used when left out), `{"kind": "modified", "approvalNumber": "...", "approvedOn": "2027-05-01"}` or `{"kind": "notAdopted"}`. |
| `settings` | Optional. Another answer to an open question: `intermediateRounding` (`none`, `twoDecimals`), `halfRounding` (`up`, `down`, `toEven`), `floorPlace` (`termGrade`, `finalGrade`, `printedCard`, `nowhere`), `compositeOrder` (`termsFirst`, `partsFirst`), `remedialGradeIsRounded` (`true`, `false`). The first value of each list is used when it is left out. |
| `approvedChanges` | Optional, only with `modified`. `{"passMark": 80, "weights": [{"group": "academic", "writtenWorks": 25, "performanceTasks": 45, "examinations": 30}]}`. |

### How to read a result

- `ok: false` means the input is wrong or no rule covers it. `error` says why in plain words, and `output` is null.
  A field that the operation does not know is an error too, so a misspelled name is never ignored.
- `ok: true` with `"state": "held"` means the input is fine but something is still missing. The field you asked
  for is null, never 0, and `reasons` says what is missing.
- `ok: true` with `"state": "given"` is an answer. Some operations only read the rules and have no `state`.
- `assumptions` lists the open questions the answer was worked out with. `otherReadings` lists the other whole
  grades that another answer to such a question would give, and `couldDiffer` is true when there is at least one.
- A percentage or an average is shown with two decimals. The field ending in `Exact` is the exact fraction, for
  example `"149/2"`. Rounding always starts from the exact number.
- A grade that is a whole number by definition (term grade, final grade, remedial class mark) may be given with
  decimals. It is rounded first, and `notes` says so. An exact half keeps its other whole grade in `otherReadings`.
- `finalGradeWithoutFloor` in a result is the final grade when the lowest grade of 60 is applied nowhere. Wherever an
  input takes `finalGrade`, it also takes `finalGradeWithoutFloor`, so the next result can show what 60 changed.

### Learning areas

Say which weights to use with `learningArea` or with `group`.

| `group` | Grades | Names accepted as `learningArea` |
| --- | --- | --- |
| `academic` | 2 to 10 | English, Ingles, Filipino, Mathematics, Math, Matematika, Science, Agham, Araling Panlipunan, AP, GMRC, Good Manners and Right Conduct, Values Education, GMRC / Values Education |
| `makabansa` | 2 and 3 | Makabansa |
| `eppTle` | 2 to 10 | EPP, TLE, EPP / TLE |
| `mapeh` | 2 to 10 | MAPEH, Music and Arts, PE and Health, or one of the four parts |
| `shsCore` | 11 and 12 | Core subjects |
| `shsAcademicElective` | 11 and 12 | Other Academic electives |
| `shsArtsSportsHealth` | 11 and 12 | Arts, Sports, Health and Wellness electives |
| `shsFieldArtsCreative` | 11 and 12 | Field Exposure, Arts Apprenticeship, Creative Production and Innovation |
| `shsTechPro` | 11 and 12 | TechPro electives |
| `shsResearchDesign` | 11 and 12 | Research electives, Design and Innovation |
| `shsWorkImmersion` | 11 and 12 | Work Immersion |

These are the names the weight tables print, with other spellings of them. The name of one senior high core subject or elective does not say which
row it uses, so give `group` for it.

### A score

`{"score": 18, "highest": 20}`. Three more forms: `{"score": null, "highest": 20}` is a blank,
`{"status": "excused", "highest": 20, "reason": "...", "approvedBy": "..."}` is excused, and `{"score": 0, "highest": 20}`
is a real zero. `status` may be `recorded`, `blank` or `excused` and is worked out when left out.

## Operations

Every example uses made-up numbers. The outputs shown leave some fields out. The tests run each example and check
the fields that are shown.

### gradingMode

How a grade level is graded. No input fields.

Output: `system` (`descriptive` or `numerical`), `zeroBased` and `transmuted` (null when descriptive), `ratings` and
`ratedBy` (`learningArea` or `developmentalDomain`, null when numerical), `passMark`, `minimumGrade`, `minimumGradePlace`,
`terms`, `adoption`, `source`.

```json
{ "operation": "gradingMode", "schoolYear": 2027, "gradeLevel": 3 }
```
```json
{ "system": "numerical", "zeroBased": true, "transmuted": false, "ratings": null, "passMark": 75 }
```

### weights

Input: `learningArea` or `group`.

Output: `group`, `writtenWorks`, `performanceTasks`, `examinations` (whole percentages of the term grade: 27 means 27%),
`examSplit` (`firstSummative`, `secondSummative`, `termExam`, whole percentages of the examinations), `source`, `open`,
`question`. An examination the group does not have is null, and `examSplit` is null when it has none at all.

The example is a school with invented weights of its own.

```json
{ "operation": "weights", "schoolYear": 2027, "gradeLevel": 8, "input": { "learningArea": "Science" },
  "adoption": { "kind": "modified", "approvalNumber": "INVENTED-1", "approvedOn": "2027-05-03" },
  "approvedChanges": { "weights": [ { "group": "academic", "writtenWorks": 41, "performanceTasks": 46, "examinations": 13 } ] } }
```
```json
{ "group": "academic", "writtenWorks": 41, "performanceTasks": 46, "examinations": 13 }
```

### missingScore

What one kind of missing score does. Input: `kind`, one of `blank`, `excused`, `zero`, `emptyComponent`.

Output: `treatment` (`holdTheTerm`, `leaveOut`, `countAsEntered`), `countsInRawTotal`, `countsInHighestTotal`,
`termCanBeFinal`, `assumptions`.

```json
{ "operation": "missingScore", "schoolYear": 2027, "gradeLevel": 5, "input": { "kind": "blank" } }
```
```json
{ "treatment": "holdTheTerm", "countsInRawTotal": false, "countsInHighestTotal": false, "termCanBeFinal": false }
```

### componentPercentage

The percentage score of one component. Input: `component` and

- for `writtenWorks` or `performanceTasks`: `scores`, a list of scores
- for `examinations`: `learningArea` or `group`, and `firstSummative`, `secondSummative`, `termExam`, one score each

Output: `state`, `reasons`, `percentage`, `percentageExact`, `assumptions`. For the first two also `rawTotal`, `highestTotal` and
`warnings`. For examinations also `examinations`, a list with `name`, `percent`, `percentage` and `percentageExact`.

```json
{ "operation": "componentPercentage", "schoolYear": 2027, "gradeLevel": 5,
  "input": { "component": "writtenWorks", "scores": [ { "score": 3, "highest": 5 }, { "score": 12, "highest": 15 } ] } }
```
```json
{ "state": "given", "rawTotal": 15, "highestTotal": 20, "percentage": 75, "percentageExact": "75" }
```

### initialGrade

Input: `learningArea` or `group`, and one of these two.

- Raw scores: `writtenWorks` and `performanceTasks` (lists of scores), `firstSummative`, `secondSummative`, `termExam`
  (one score each).
- `percentages`, an object with `writtenWorks`, `performanceTasks`, and either `examinations` or `firstSummative`,
  `secondSummative` and `termExam`. Each is a number from 0 to 100.

Leave out what the learning area does not have. A score for an examination that does not count is an error.

Output: `state`, `reasons`, `initialGrade`, `initialGradeExact`, `components` (each with `component`, `weight`, `rawTotal`,
`highestTotal`, `percentage`, `percentageExact`, `weightedScore`, `weightedScoreExact`, `examinations`), `assumptions`,
`warnings`.

```json
{ "operation": "initialGrade", "schoolYear": 2027, "gradeLevel": 9,
  "input": { "learningArea": "TLE", "percentages": { "writtenWorks": 70, "performanceTasks": 91, "examinations": 63 } } }
```
```json
{ "state": "given", "initialGrade": 81.2, "initialGradeExact": "406/5" }
```

### transmute

Input: `initialGrade`. Only school year 2026-2027 has a table. In later years `transmutationApplies` is false,
`transmutedGrade` is null and `termGrade` is the rounded initial grade.

Output: `state`, `reasons`, `transmutationApplies`, `transmutedGrade`, `termGrade`, `gradeBeforeFloor`, `floorUsed`,
`couldDiffer`, `otherReadings`, `assumptions`.

```json
{ "operation": "transmute", "schoolYear": 2026, "gradeLevel": 6, "input": { "initialGrade": 84.9 } }
```
```json
{ "transmutationApplies": true, "transmutedGrade": 87, "termGrade": 87 }
```

### termGrade

Input: the same as `initialGrade`, or only `initialGrade` (a number, no learning area needed).

Output: `state`, `reasons`, `termGrade`, `gradeBeforeFloor` (the whole grade before the lowest grade of 60),
`floorUsed`, `initialGrade`, `initialGradeExact`, `transmuted`, `descriptor`, `descriptorFilipino`, `components`,
`couldDiffer`, `otherReadings`, `assumptions`, `warnings`.

```json
{ "operation": "termGrade", "schoolYear": 2027, "gradeLevel": 7,
  "input": { "learningArea": "Mathematics",
    "writtenWorks": [ { "score": 14, "highest": 20 }, { "score": 26, "highest": 30 } ],
    "performanceTasks": [ { "score": 41, "highest": 50 } ],
    "firstSummative": { "score": 12, "highest": 20 },
    "secondSummative": { "score": 15, "highest": 20 },
    "termExam": { "score": 33, "highest": 50 } } }
```
```json
{ "state": "given", "termGrade": 77, "gradeBeforeFloor": 77, "floorUsed": false, "initialGrade": 77.07,
  "descriptor": "Connecting", "couldDiffer": false }
```

### finalGrade

Input: `termGrades`, a list in term order with null for a term that has no grade, and optionally `termsTaught`, for
example `[1, 2]`. Without `termsTaught` all three terms are needed. Or `sum`, the sum of the printed term grades, with
`count`, the number of terms taught.

A grade a transferee brings goes into `outsideGrades`, a list of `{"school", "term", "grade", "evidence"}`, all four
needed. The same term is null in `termGrades`. The grade must be whole. It is averaged as it was given and never
rounded, raised to 60 or looked up in a table. `outsideTerms` in the result lists those terms.

Output: `state`, `reasons` when held, `finalGrade`, `beforeRounding` (the same average before it became a whole number,
to ten decimals), `mean` (to two), `meanExact`, `passed`, `descriptor`, `termsAveraged` (null when `count` is below 3),
`outsideTerms`, `finalGradeWithoutFloor` and `passedWithoutFloor` (null with `sum`), `couldDiffer`, `otherReadings` (here
each one also has `passed`), `assumptions`.

```json
{ "operation": "finalGrade", "schoolYear": 2027, "gradeLevel": 7, "input": { "termGrades": [82, 85, 87] } }
```
```json
{ "state": "given", "finalGrade": 85, "beforeRounding": 84.6666666667, "meanExact": "254/3", "passed": true, "descriptor": "Benchmarking" }
```

### compositeGrade

A learning area graded in parts. Input: `area` (`"MAPEH"` when left out, or `"Effective Communication"`), optionally
`termsTaught`, and `parts`, a list of `{"name", "termGrades", "outsideGrades"}`, the last one optional. When only final grades of the parts are known, use
`{"name", "finalGrade"}` for every part instead. The order of averaging then cannot be compared.

Output: as `finalGrade`, plus `termGrades` (the whole area for each term), `finalGradeInOtherOrder`, `ordersDiffer`,
`parts`, `failedParts` and `warnings`. With `finalGrade` parts these six are left out.

```json
{ "operation": "compositeGrade", "schoolYear": 2027, "gradeLevel": 10,
  "input": { "parts": [ { "name": "Music and Arts", "termGrades": [70, 72, 74] },
                        { "name": "PE and Health", "termGrades": [84, 86, 88] } ] } }
```
```json
{ "state": "given", "termGrades": [77, 79, 81], "finalGrade": 79, "finalGradeInOtherOrder": 79, "ordersDiffer": false,
  "passed": true, "failedParts": ["Music and Arts"] }
```

### generalAverage

Input: `learningAreas`, a list of `{"name", "finalGrade", "units"}`. `units` is needed in Grades 11 and 12 and not used
below. An area with parts is given once, by its own name: a list with Music, Arts, PE or Health is an error in Grades 2
to 10, and so is one area under two names. A missing unit or final grade holds the average.
Or `sum`, the sum of the final grades, with `count`, the number of learning areas. In Grades 11 and 12 that is held,
because a sum does not say the units.

Output: `state`, `reasons` when held, `generalAverage`, `beforeRounding` (the same average before it became a whole
number, to ten decimals), `mean`, `meanExact`, `totalUnits`, `descriptor`, `couldDiffer`,
`otherReadings`, `assumptions`.

```json
{ "operation": "generalAverage", "schoolYear": 2027, "gradeLevel": 11,
  "input": { "learningAreas": [ { "name": "Invented core subject", "finalGrade": 80, "units": 3 },
                                { "name": "Invented elective", "finalGrade": 92, "units": 1 } ] } }
```
```json
{ "state": "given", "generalAverage": 83, "beforeRounding": 83, "totalUnits": 4 }
```

### descriptor

Input: `grade` for a grade level with numbers. For a descriptive one: `code`, and optionally
`numericEquivalentRequired: true` for a paper that formally requires numbers.

Output for a number: `grade` (after rounding), `english`, `filipino`, `lowest`, `highest`, `meaning`, `couldDiffer` (an
exact half that would get other words the other way). For a code: `code`,
`english`, `filipino`, `numericEquivalent` (`lowest`, `highest`, `mustSay`, or null).

```json
{ "operation": "descriptor", "schoolYear": 2027, "gradeLevel": 4, "input": { "grade": 83 } }
```
```json
{ "grade": 83, "english": "Benchmarking", "filipino": "Napamamalas", "lowest": 80, "highest": 89 }
```

### remedial

Input: `finalGrade` (one that failed) and `remedialClassMark`.

Output: `state`, `recomputedFinalGrade` (null when `remedialGradeIsRounded` is false), `mean`, `meanExact`, `passed`,
`passDependsOnRounding`, `passDependsOnFloor`, `otherReadings` (each with `passed`), `assumptions`.

```json
{ "operation": "remedial", "schoolYear": 2027, "gradeLevel": 8, "input": { "finalGrade": 68, "remedialClassMark": 80 } }
```
```json
{ "state": "given", "recomputedFinalGrade": 74, "mean": 74, "passed": false, "passDependsOnRounding": false }
```

### promotion

Input, one of these:

- `learningAreas`, a list of `{"name", "finalGrade", "remedialClassMark", "prerequisiteOf"}`. The last two are optional.
  `remedialClassMark` is only for an area that failed. `prerequisiteOf` is a list of senior high subjects.
- `failed`, the number of failed learning areas, and `stillFailed`, the number still failed after the Summer Remedial
  Class. Leave `stillFailed` out before that class ends.
- For a descriptive grade level: nothing, or `decision` with `retain`, `reason`, `interventions` and
  `parentsConsultedOn`.

`absence` is optional with all three: `classDays`, `daysAbsent` and `decision`, the same as in the operation `absence`. Over
the limit without a decision, `isFinal` is false. A decision of no credit gives `retained`.

`generalAverage` is accepted and not used, because it does not promote anybody.

Output: `state`, `outcome` (`promoted`, `summerRemedialClass`, `conditionallyPromoted`, `retained`, `schoolDecides`), `isFinal`
(false when the school head must decide), `reason`, `failedAreas`, `remedials`, `backSubjects`, `termsForBackSubjects`,
`blockedSubjects`, `dependsOnRounding`, `dependsOnFloor`, `otherOutcomes` (each with `key`, `choice`, `outcome` and
`notPassed`), `assumptions`. For a descriptive grade level only `state`, `outcome`, `isFinal`, and
`reason` or `reasons`.

```json
{ "operation": "promotion", "schoolYear": 2027, "gradeLevel": 9,
  "input": { "learningAreas": [ { "name": "English", "finalGrade": 81 },
                                { "name": "Science", "finalGrade": 70, "remedialClassMark": 76 } ] } }
```
```json
{ "state": "given", "outcome": "conditionallyPromoted", "isFinal": true, "backSubjects": ["Science"], "termsForBackSubjects": 1 }
```

### award

Input: `award`, one of

- `academicExcellence` (used when left out): `generalAverage`, `finalGrades` (a list), `hasDerogatoryRecord` (`true` or `false`).
  Output: `state`, `qualifies`, `schoolChooses` (the award is given in this grade level only if the school wants to),
  `reasons`, `dependsOnRounding`, `couldDiffer`, `assumptions`, `warnings`.
- `academicExcellenceList`: `learners`, a list with `name` and the three fields above. Output: `awardees`,
  alphabetical with ñ after n, `notDecided` (each with `name` and `reason`), and `couldDiffer`, the names whose result
  another answer to an open question would change.
- `learningArea`: `learners`, the whole batch in one learning area, a list of `{"name", "finalGrade"}`. Output:
  `awardees`. One missing grade holds the award, because the highest grade is then not known.

```json
{ "operation": "award", "schoolYear": 2027, "gradeLevel": 6,
  "input": { "award": "academicExcellence", "generalAverage": 92, "finalGrades": [95, 93, 79], "hasDerogatoryRecord": false } }
```
```json
{ "state": "given", "qualifies": false, "schoolChooses": false, "reasons": ["A final grade is below 80."] }
```

### absence

Input: `classDays` (of the whole school year), `daysAbsent` (half days allowed), and optionally `decision` with `exempted`,
`reason`, `document` and `decidedOn`.

Output: `state`, `overLimit`, `percent`, `percentExact`, `limitPercent`, `mostDaysAllowed`, `schoolHeadMustDecide`,
`contactParents` (the learner reached the early warning), `automaticFailingGrade` (always false), `assumptions`,
`warnings`.

```json
{ "operation": "absence", "schoolYear": 2027, "gradeLevel": 8, "input": { "classDays": 210, "daysAbsent": 45 } }
```
```json
{ "overLimit": true, "limitPercent": 20, "mostDaysAllowed": 42, "schoolHeadMustDecide": true, "contactParents": true,
  "automaticFailingGrade": false }
```

### calendarFacts

Input, all optional: `classDays`, `startsOn` (`2027-06-14`) and `terms`, to check a school's own calendar.
Or `part`, one of `openingBlock`, `instructionalBlock`, `endOfTermBlock`, `breakDates`, `classDaysByMonth`.

Output: `termCount`, `terms` (each with `term`, `first`, `last`, `classDays`, or null when no dates are out),
`totalClassDays`, `mostClassDays`, `fewestClassDays`, `earliestStart`, `latestStart`, `problems` (against the law), `warnings`,
`assumptions`.

With `part`, only `endOfTermBlock` of 2026-2027 has an answer: `endOfTermBlocks` (each with `term`, `first`, which is
null because it is not known, and `last`), `fewestDays`, `mostDays`, `progressReportsOnDay`, `source`. The other parts and
the other years give `ok: false` with "not known".

```json
{ "operation": "calendarFacts", "schoolYear": 2027, "input": { "classDays": 225 } }
```
```json
{ "termCount": 3, "terms": null, "mostClassDays": 220, "earliestStart": "2027-06-07", "latestStart": "2027-08-31",
  "problems": ["225 class days are more than the 220 the law allows."] }
```
