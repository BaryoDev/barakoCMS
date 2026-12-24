# Running test cases

`POST /api/config/test` runs the [test cases](delivering-a-client-project.md#test-cases-in-the-document) of a tenant
against a configuration and says what happened. It sends nothing. It writes nothing to the tenant except one audit
entry.

## How a run goes

The server makes a scratch tenant, copies the tenant's own configuration into it, lays your document over that, and
runs each case there. For a case it saves the entry the event is about, queues the workflows that event fires, runs
them to the end, and checks what the run would have sent. Then it removes the scratch tenant, whether the cases
passed, failed, threw or the request was cancelled.

Between two cases the entries, the workflow runs, the outbox and delivery rows and the numbers the first case took are removed, so each case starts
from the same state. A numbered value does not depend on the order of the cases or on `only`.

Email, SMS, requests and file writes of a case never leave the server. The scratch tenant has its own capture, which
holds what each would have sent, and a case checks that. A server where a sender cannot be captured, or where the
removal cannot be shown complete, answers 503 and runs nothing.

## The call

```json
{
  "document": { "version": 1, "tests": { "ticket-emails-ops": { ... } } },
  "only": ["ticket-emails-ops"]
}
```

`document` is a config document, the format `GET /api/config/export` writes. It is not applied to the tenant. A section
it carries replaces the tenant's section in the scratch tenant, as it would on apply. A section it leaves out stays as
the tenant has it, so a document with only `tests` runs the tenant's cases against the tenant's own configuration.
`only` names the cases to run, and leaving it out runs every case the document and the tenant hold.

The answer has `passed`, the counts `ran`, `failed` and `notRun`, `notes`, and one entry in `cases` for each case:

- `passed` is true when every expectation held.
- `failures` lists each difference as `expect` (the path, such as `emails[0].subject`), `expected` and `actual`.
- `captured` holds what the case would have sent: `emails`, `sms` and `requests`. It also holds what the run left in
  the test tenant: `created` (entries a workflow made), `published` (messages a Publish step stored), `builds` (builds a
  BuildHook step left pending, as a preset and the host of the hook) and `queries` (the rows of each saved query the case
  names).
- `runs` holds the workflow runs, each with its steps. A step whose action does not say it is safe in a test has
  `skippedInTest` set and was not run. A case lists such an action under `expect.skipped`, or it fails.
- `truncated` is true when the case ran past a bound.

A case that fails is a 200 with the failure in it. `passed` is false when any case failed or did not run.

A run that is stopped, because the client went away or the call ran out of time, ends the case it was in and the cases
after it as `notRun`, each with a reason. A run stopped while the configuration is still being applied reports every case
as `notRun`. The scratch tenant is removed all the same.

A case is also `notRun` when a step of a workflow it fired failed because the test tenant lacks a request definition or an
email template. The reason names the workflow, the step and what is missing, and says which section would carry it. No
expectation, including `expect.runs` naming `Failed`, turns it into a pass, since the result would be about the test
tenant and not about the configuration.

In this version the test tenant never gets request definitions or email templates. So a case whose workflow has a
Request step, or an Email step that names a template, is reported `notRun` with that reason every time, and a tenant
with such a workflow gets no green case for the type it triggers on. Whether a later version copies them in is still to
be decided.

## What a run checks

`emails`, `sms`, `requests`, `entries`, `none`, `runs`, `queries`, `created`, `published` and `builds`. An `emails`, `sms` or `requests` list has to match what the
case sent, in any order, and the count has to match: an extra message fails the case, and a message of another kind is not
counted. For an email, `to` ignores case, `subject` has to match exactly and `bodyContains` is a plain substring of the
body. For an sms, `to` is the number and `bodyContains` is read from the message. For a request, `request` is the name of
the request definition, `method` ignores case and `bodyContains` is read from the body it would have sent. Since the
test tenant has no request definitions, a Request step cannot produce one and the case is `notRun`; an item under
`requests` can match a request a Webhook step would send, which is captured. An `entries`
item names a `ref` of a given or saved entry and checks its `state` (exact) or its `status` (ignores case), read when the
workflows have ended. `none` fails for a kind that sent anything. A `runs` item passes when a run of that workflow exists
and, if it names a `status`, one run has it.

A run a case started that ends `Failed` or `PartiallyFailed` fails the case, even when nothing else was expected of it,
unless `expect.runs` names that workflow with the status it ended in. The failure is `failed.<workflow>`, and it names
the step and the reason. A case that wants a run to fail says so under `expect.runs`.

A run left `Parked` at the end of a case (a Wait, a Decision or a callback, none of which a test run answers) fails the
case the same way, as `parked.<workflow>`, naming the step and what it waits for, unless `expect.runs` names the workflow
with the status `Parked`. The steps after it did not run.

A `queries` item names a saved query and the number of rows it returns: `{ "query": "open-tickets", "rows": 3 }`. Saved
queries are not part of a config document, so the route reads the ones the cases name from your tenant and copies them into
the test tenant, where each runs once the event and its workflows have ended and its rows are counted. The caller needs
`manage_queries` for it, and a call copies at most 100 queries. A case names at most 10. Only the number of rows is
returned. The query reads with no user, so only Public fields pass, and a query that names a field that is not Public is refused and
the failure says so. It reads the entries of the test tenant alone, so a row of your tenant is never counted. A query your tenant does not have, or has deleted, makes the case `notRun`, and the plan of the document notes it.
A query the filter of which needs a parameter is refused, and the failure says so.

A `created` item matches an entry a workflow made, by `type` and by `data`. Each field in `data` has to equal the entry's
as text, or as a number when both are numbers. The entries the case gives and the one its event saves are not counted. Like
messages, the list has to match in any order and the count has to match.

A `published` item matches a message a Publish step stored, by `topic`, `messageType` and `bodyContains`. A `builds` item
matches a build a BuildHook step left pending, by `preset` and `urlContains` (a plain substring of the hook's address).
Both are read from the rows the run stored in the test tenant, and neither is sent: the outbox sender and the build sweep
never list a test tenant. A returned build names the host of the hook and not the rest of its address, which can be its
secret, and a failure on `urlContains` shows the host too. `none` also takes `created`, `published` and `builds`.

At most 100 rows of each of these kinds are read for a case. A case that made more fails and says the rest were not read.

The event is `save`, `transition` or `schedule`. For `save`, the entry named by `when.entry` is saved, with `when.data`. A `when.entry` that `given.entries` does not give
is a new entry of type `when.type`, and its workflows are the ones for `Created`. A `when.entry` that `given.entries`
gives is an update: the values in `when.data` are laid over the ones the entry has, a value the case does not name is
kept, and the workflows are the ones for `Updated`. It is saved as the system, so a case does not test who may do what.

A `transition` event makes the transition `when.transition` (the name the type declares, ignoring case) on the entry
`when.entry`, which has to be one `given.entries` gives. It is made as the system with the permission checks skipped, so a
case does not test who may make it, and every other check applies: the transition has to start from the entry's state, the
fields it requires have to come in `when.data`, and the type's rules and before-save hooks run. A transition that is
refused fails the case at `when`, names why, and queues no workflow. A made transition queues the workflows for that
transition, and not the ones for an update, as the server does. When `when.data` carries values, they are an update of
their own, so the workflows for an update run too.

A `schedule` event sweeps the workflows that have a `dateSchedule` as of `when.now`, a full date and time with a zone, such as
`2026-12-09T10:00:00Z` or `2026-12-09T12:00:00+02:00`, from 2000 to 2100, over the entries `given.entries` gives.
A date alone, a time alone and any other spelling are refused, since the server would fill the rest from its clock. It runs the sweep the server runs, handed the
test tenant and nothing else, so no other tenant is read and nothing of a real tenant is queued. The moment is an argument
of the sweep and no clock of the server changes. The server's own grace (`Workflows:ScheduleGraceDays`) and page size
(`Workflows:SchedulePageSize`) apply, so a case can show that a reminder is not sent for an entry whose time is past the
grace. A schedule event takes no entry, type, transition or data of its own.

`given.entries` are saved in the scratch tenant before the event, through the same checks a save makes (the type, its
fields, its rules, its numbering). Each has a `ref`, a `type`, `data`, and optionally a `state` (set on the entry as it is,
with no transition) and a `status` (`Draft` unless the case says otherwise). A given entry is saved and queues nothing, so
no workflow runs for it. What it would have sent is dropped before the event, so `expect` is about the event only. A
given entry the checks refuse fails the case at `given.entries[i]` and the event does not run. A `ref` is not replaced in
`data`, so a given entry cannot hold a reference to another given entry.

## What the scratch tenant has

The tenant's content types, numbering, workflows, connectors and stored cases, and the sections of your document. It
also has the entries a case gives, and no others, and the saved queries the cases expect the rows of, which are copied in
for the run.

It does not have request definitions, email templates, users or files. A Request step, a `Wait` step that polls, or an Email step that names a
template, fails in a test, and the failure says the test tenant lacks it. The case is then `notRun`, as above. It does
not have the workflows a module seeds. It does not have the `siteSettings` section or the `queries` section: a saved query is checked against what the person who saves it may read, which a case, running as the system, has no one to judge, so a case's expected rows are the ones the real tenant's query would give. It does not have `roles` or `permissionRules` either: a case runs as
the system, so they would only be read. Each section that is left out is named in `notes`, as is a section you cannot
read, and anything the export says it could not carry, such as two workflows with one name.

## Requiring the cases on apply

An apply can run the cases first and refuse to write when one does not hold. It is off unless you ask for it, in one of
two ways. A call sends `requireTests`: `true` on `POST /api/config/apply` or `POST /api/config/packages/install`. Or an
operator sets `Config:Tests:RequireOnApply` to `true`, which holds every apply and package install that does not say. A
call that sends `requireTests: false` is never held, whatever the setting says, so an operator can always apply without
the cases by saying so. With the setting off (the default) and no `requireTests`, an apply and an install are exactly
what they were: no case runs, no scratch tenant is made and the answer has no `tests`.

When it is on:

1. The document is planned first. A document the apply would refuse anyway (errors, a refusal, a conflict, or a
   destructive change without `allowDestructive`) runs no case, and the apply answers as it always has.
2. Otherwise the cases run as `POST /api/config/test` runs them, with the document laid over the tenant's configuration.
   The caller needs `run_workflows` as well as `manage_config`, the run takes a place in the same scratch ledger, and the
   same limits, admission and `config.tested` audit entry apply. A full ledger or a run going for the tenant is
   the same 409, and a server that cannot run tests is the same 503.
3. A case that fails or does not run answers 409 with the plan in `sections` and the cases in `tests`. Nothing is
   written, and a `config.refused` entry says why (`requireTests` is `failed` when a case failed or did not run, `not-run` when the cases could not be run, and `off` when `Config:Tests:Enabled` is off).
4. When every case passes, the apply goes on as usual and its answer carries `tests`, the same body the route answers.

No cases at all is a pass, with the note "There are no test cases to run.", so turning the setting on does not block a
tenant that has none yet. It runs nothing: it makes no scratch tenant, takes no place, writes no `config.tested` entry and
is not counted in the calls a minute below, so a busy server does not refuse it. The cases that run are the ones in the
document's `tests` section when it has one, and otherwise the ones the tenant stores.

An apply runs every case the tenant holds, since it has no `only`. A tenant with more cases than
`Config:Tests:MaxCasesPerRun` (25 unless raised, at most 100) is refused with a 409 that says so. Raise the setting, or
send `requireTests` as false. A tenant that stores more than 100 cases cannot be held to them by an apply.

A call that runs cases is held to what the route is: the document is at most 2 MiB (409 otherwise, before anything runs, and only when there is a case to run),
and the user has 6 such calls a minute. The apply counts in the same bucket as `POST /api/config/test`, so the two share
the 6, and one past them answers 429 with a `Retry-After` header and the line "Too many calls have run test cases in the last minute".

| Answer | When |
|---|---|
| 200 | every case passed (`tests` is in the answer), or the cases were not required |
| 400, 403, 409 | as the apply answers without the flag, for a document it refuses |
| 403 | the caller lacks `run_workflows`, or a capability the cases need (`manage_queries` for `expect.queries`), and no case ran. A capability the apply itself asks for (the write one for a section) is refused as the apply refuses it, before any case runs |
| 429 | the user has used the calls a minute that run cases |
| 409 | a case failed or did not run, the cases could not run (a bound, the document is over 2 MiB, a place is taken, the document does not apply in the test tenant), or `Config:Tests:Enabled` is off while the cases are required |
| 503 | this server cannot promise a test sends nothing and is removed |

The cases run against the tenant as it is when they start, and the apply that follows writes under its own transaction
and conflict checks. A change made by someone else in between is not compared.

A solution package carries cases when its file has a `tests` section, since that is a section like any other. Both
`POST /api/config/packages/install` (a first install) and an upgrade through the same route take `requireTests` and
`Config:Tests:RequireOnApply` as an apply does, with the file laid over the tenant's configuration, and the answer
carries `tests` in `plan`. `POST /api/config/packages/plan` and `POST /api/config/plan` never run the cases.

Not covered: a tenant import (`POST /api/tenants/import`) and the seed file read at startup apply a document without the
cases, and so does the removal of a package. They write to a tenant that is new or to the host's own file, and neither
takes `requireTests`.

## Kinds a module adds

A module can add a kind of expected outcome (a key of `expect`) and a kind of event (a name for `when.event`) without a
change to core. A key starts with the module's name and a dot, such as `Shop.reportSent`, and core's own keys keep working
as they are. An event takes its own fields beside `event`, and none of `entry`, `type`, `data`, `transition` and `now`:

```json
{
  "when": { "event": "Shop.closeDay", "day": "2026-12-01" },
  "expect": { "Shop.reportSent": { "times": 1 }, "none": ["sms"] }
}
```

The module checks the value of its kind when the case is planned, and judges it when the case has run, against the
captured items, the workflow runs and the entries of the case. A difference it reports is a failure with `expect` set to
its key (and its own path after it), `expected` and `actual`, at most 10 for one kind. A key that no module added is
refused as any other unknown field is (`expect.<key>: a test case has no such field.`), and so is a case that names more
than 10 module keys in `expect`.

A kind runs only in the scratch tenant. It is handed the value of the case and, for an event, a context that can save an
entry, queue its workflows and record an item in the capture, all in the scratch tenant, and nothing else: no service, no
session and no tenant. A kind that throws, answers nothing or does not end within the time of a case fails the case with a
sentence core wrote. The exception's text is not in the answer, the audit entry or the log. A kind that blocks its thread
is cut at the time of a case as well, and the event has that time to itself and the kinds judged after the workflows have run share one more. A call is not started
when none of it is left (the case is not run) or when a tenant has 4, or the host 16, calls that core stopped waiting for and
that are still going (the call is refused with a sentence core wrote). A case that is kept after its module
is taken away is refused as a case with an unknown field is, so remove its cases (a `tests` section without them) before
the module. Items an event records appear
in `captured.requests` with their own `kind`. See `MODULES.md` ("Config test kinds") for how a module adds them.

## Who may run it

The caller needs `manage_config`, `run_workflows`, and for each section the document carries the capability a plan of
that section needs (`manage_workflows` for `workflows`, `manage_content_types` for `contentTypes`, and so on). The
tenant is the caller's own. A case cannot name another tenant, and a type of another tenant is not there.

## Limits

| Limit | Setting | Past it |
|---|---|---|
| The route is on | `Config:Tests:Enabled` (default true) | 404 |
| An apply or install requires the cases | `Config:Tests:RequireOnApply` (default false), or `requireTests` on the call | 409 when a case fails or does not run |
| Cases in one call | `Config:Tests:MaxCasesPerRun` (25, up to 100) | 400, name fewer in `only` |
| Action attempts in a case | `Config:Tests:MaxActionsPerCase` (50, up to 500) | the case ends truncated and fails |
| Time for one case | `Config:Tests:CaseTimeoutSeconds` (20, up to 120) | the case fails |
| Time for a whole call | `Config:Tests:RunTimeoutSeconds` (120, up to 300) | the cases left are not run |
| Rows in the scratch ledger, stuck ones included | `Config:Tests:JanitorBatch` (5 or twice `MaxRunning`, up to 100) | 409, earlier runs are not cleaned up, and a warning with the counts is logged |
| Runs at once | `Config:Tests:MaxRunning` (1, up to 8), and one for each tenant | 409 |
| The document | 2 MiB | 400 |
| Calls from one user | 6 a minute | 429 |
| Items listed for a case | 20 of each kind (`captured.omitted`), 50 runs (`runsOmitted`), 20 steps for a run (`stepsOmitted`) | the rest are counted, not listed |
| Errors listed | 20 (`errorsOmitted`) | the rest are counted, not listed |
| Entries a case gives | `Config:Tests:MaxEntriesPerCase` (20, up to 100) | 400 when the document is checked, and a stored case over it fails at `given.entries` |
| Size of the entries a case gives | 64 KiB of data | the same |
| What a case captures | 100 items and 256 KiB | the case fails and says the rest were dropped |
| Rows read for `created`, `published` and `builds` | 100 of each kind for a case | the case fails and says the rest were not read |
| Saved queries a case expects the rows of | 10 | 400 when the document is checked |
| Saved queries a call copies | 100 | 400, name fewer cases in `only` |
| The moment of a `schedule` event | 2000-01-01 to 2100-01-01 | 400 when the document is checked |
| One saved query | 5 seconds | the case fails and says the query was refused |

Every returned text has credentials and tokens masked (email addresses and long ids are left, since they came from your own document) and is cut at 2000 characters, and a line in `errors`, a step's error or a request field at 500. A `bodyContains` of a `published` item and a field of `data` in a `created` item are matched against the same masked text cut at 2000 characters, so a fragment past the 2000th character is not found. Nothing a case produced is written
to a log: a case that throws is reported with the name of the exception and nothing else.

## Metrics

| Metric | Type | Meaning |
| --- | --- | --- |
| `barakocms_scratch_runs` | gauge | Scratch run rows in the ledger, as the janitor read them on its last pass. |
| `barakocms_scratch_runs_stuck` | gauge | Rows that have failed `Config:Tests:StuckAfterPasses` passes. They no longer hold a place for a run. A value above 0 means a scratch tenant could not be cleaned: see the log and `docs/configuration.md`. |

Both are set by the janitor, never from a scrape, and have no labels.

## Audit

Each run that starts writes one `config.tested` entry in the audit log: who ran it and how many cases ran, failed and
did not run. It holds no case key, address or text. It is written once for every run that starts, whether the cases
ran, were stopped, or the run ended in a server fault (which adds `faulted`), and it is written even when the client has
gone away, under its own token with a bound of 10 seconds. A call refused before a run starts writes none.

## Status codes

A route that is off answers 404 to a caller who is signed in, holds `manage_config` and is within the rate limit, before
the request is bound, so a body that is not even JSON gets the same answer. The checks every route makes come first: an
anonymous caller still gets 401, a caller without `manage_config` 403, and a caller past the limit 429. Whether a route
that is off should answer 404 to everyone, which would mean leaving it out when the server starts, is still to be
decided.

The cases are judged before a run is admitted (the count, and the names in `only`), so a call refused for them takes no
place and makes no scratch tenant, and answers 400 even while another run holds the place.

The document is read as `POST /api/config/plan` reads it. A body that is not JSON, or a `document` that is not an
object, is the same 400 the plan answers. A document the plan refuses (no version, a section that is not an object, a
section this server does not know) is a 400 with the same lines in `errors`. A section error the plan reports (a value
of the wrong type, a reference to something that is not there) is a 400 with the error in `errors`, led by its section
and cut at 500 characters, and no case runs.

The route checks more than a plan of your document does, because it applies your document merged with the tenant's
stored configuration. So it can answer 400 where a plan of the document alone reports nothing. Two cases are known. A
stored numbering rule, or a stored workflow's schedule or transition, that names a content type your document's
`contentTypes` leaves out fails, and the line names the section and the rule. A stored workflow whose `ForEach` names a
workflow a module seeds fails, because the test tenant does not get module workflows in this version, so every run for
that tenant answers 400 naming it.

A write conflict while the test tenant is filled answers 400 with the engine's text that another write got there
first. Trying again is the fix.

An exception is a 500, as on a plan or an apply. The one exception is a `JsonException`, which this route answers
400, as a plan or an apply does. Its body is one fixed sentence, "The server could not read data it holds to answer
this request.", with nothing of the exception in it. The host logs the exception at error level.

| Status | When |
|---|---|
| 200 | The cases ran, passed or not |
| 400 | The caller's document or cases are wrong: it is not a document, a section of it (or of the tenant's configuration merged with it) fails to apply, `only` names a case nobody has, there are too many cases, the cases expect the rows of more than 100 saved queries, or it is over 2 MiB. Also a write conflict while the test tenant is filled, and a `JsonException` raised by the server, which is answered with the fixed sentence |
| 403 | The caller lacks `run_workflows` or a capability a section needs, or lacks `manage_queries` when a case expects the rows of a saved query |
| 404 | `Config:Tests:Enabled` is false, for a caller past the gate and the rate limit |
| 409 | A run for this tenant, or as many runs as the server allows, is going. Or the scratch ledger is full: earlier runs are not cleaned up yet, and an operator has to look at them |
| 429 | Over 6 calls a minute |
| 500 | An exception other than a `JsonException` while the configuration is applied or a case is set up, as on a plan or an apply. The host logs it in full, and the audit entry of the run is written first |
| 503 | This server cannot promise a run is captured and removed. The log says why |
