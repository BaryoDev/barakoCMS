# Spreadsheet import

`POST /api/import/analyze` previews at most 500 rows and keeps the file for 24 hours.
`POST /api/import/spreadsheet` imports the whole file, sent again or named by the id analyze returned.
A kept sheet with more than 500 rows is imported in the background, up to 50,000 rows.

## Request

Multipart form. Needs the create permission on the target content type, the same as
`POST /api/import/content`, checked for the type and again for each row as it will be stored.

| Field | Meaning |
| --- | --- |
| `file` | The .xlsx or CSV. Send this or `sheetId`. |
| `sheetId` | The `sheetId` analyze returned. Used only when no file is sent; a `sheetId` beside a file is ignored. |
| `contentType` | Target content type. Must exist. |
| `headerRow` | Zero-based header row, numbered as analyze numbers rows. Data starts on the next row. Default 0. |
| `mapping` | JSON object of field name to zero-based column index, for example `{"Title":0,"Body":2}`. |
| `continueOnError` | `false` (default): one bad row writes nothing. `true`: good rows are written, bad ones reported. |
| `status` | `Draft`, `Published` or `Archived`, by name. Default `Published`. Anything else, a number included, is a 400. |
| `dryRun` | `true` checks every row and writes nothing. A dry run always answers in the request. |

Mapping keys that differ only by case are refused. Blank cells are left out of the entry, so a required field fails on that row. A row with every
mapped cell blank is skipped and counted in `skippedBlankRows`.

## Importing by id

Analyze answers with `sheetId` and `sheetExpiresAt` next to the preview. Send the id with the content
type, header row and mapping, and no file:

```
POST /api/import/spreadsheet
contentType=article&headerRow=0&mapping={"Title":0}&sheetId=0b0c1c0e-...
```

The import is the same one. It checks the create permission on the type, and each row, as it does for
a file, and it applies every limit below to the kept file again, as they stand when you import and not
as they stood at analyze.

| Rule | Detail |
| --- | --- |
| Who | Only the user who analyzed it. An API key acting as its creator is that user. A key bound to a service principal gets a preview and no `sheetId`. |
| Where | The tenant it was analyzed in. |
| How long | 24 hours from analyze. After that the id stops working at once, and the file is deleted by a sweep that runs every 15 minutes. |
| How many | 10 kept files per user and tenant (`Import:MaxStoredSheets`), and 100 in all per tenant (`Import:MaxStoredSheetsPerTenant`). Analyzing an eleventh removes the user's oldest. A tenant at its 100 gets the preview and no `sheetId` until a file expires or is imported. |
| How much | 200 MiB of kept files per tenant (`Import:MaxStoredSheetBytesPerTenant`) and 1 GiB across all tenants (`Import:MaxStoredSheetBytes`), counted by the file's own bytes. The stored row is larger, because the file is held as base64 inside the document, so the table grows by about a third more than the budget. A file that would take either past its budget gets the preview and no `sheetId`, the same as at the tenant count, and no kept file is removed to make room for it. Room comes back as files expire or are imported. A file a background job holds counts until the job ends. A keep that waits more than 5 seconds behind another one for the lock that keeps the budgets exact also gets the preview and no `sheetId`, and logs at Information. With `Tenancy:DatabaseEnforcement` on, a tenant with no registry entry gets the preview and no `sheetId` as well, since the deployment total only reaches registered tenants. |
| Off switch | `Import:KeepSheets=false` keeps nothing. Analyze answers as it did before the id existed, with no `sheetId`, and the import takes the file only. |
| A failed keep | If the file cannot be stored, analyze still answers the preview, with no `sheetId`, and logs a warning. |
| How big | A file over `Import:MaxUploadBytes` is previewed and gets no `sheetId`, since the import would refuse it. |
| When it is deleted | In the transaction that commits the rows, so the file is gone exactly when the rows are in. A dry run, a refusal before the write (a bad mapping, a header row outside the sheet, too many rows), a run the rows refuse, a timeout and a crash all keep it for the next try. |

An id that is unknown, not a guid, expired, another user's or another tenant's answers 404 with the
same body, so a caller cannot tell which of them it holds. The file is never returned by any route
and is not written to a log.

Two requests that name the same id at the same moment import it once. The first takes the file inside
its transaction, the second waits for that transaction, finds the file gone and answers the same 404.
If the first run is refused or fails, the file is back and the second one imports it.

The sweep runs inside the module, so a host that has the Import module switched off does not run it.
Files kept before it was switched off stay in the table, and answer nothing, until the module runs
again or the table is dropped.

## Importing in the background

A request with a `sheetId`, no file and no `dryRun` whose sheet holds more than 500 data rows
(`Import:InlineRows`) does not write inside the request. It checks the type, the permission, the
mapping and the header row, hands the sheet to a job and answers **202**:

```json
{ "created": 0, "failed": 0, "dataRows": 1200, "skippedBlankRows": 0, "dryRun": false, "errors": [],
  "jobId": "5c0f...", "statusUrl": "/api/import/jobs/5c0f..." }
```

Up to 500 rows, or when a file is sent, the import is the one above and answers 200 as it did. The
202 carries the same body with two more fields, `jobId` and `statusUrl`, and a `Location` header. A
sheet over the inline limit, `Import:MaxRecords` included when that is lower, goes to the job, so
the first-run limit for a kept sheet is `Import:MaxSheetRows` and not `Import:MaxRecords`.

The job writes 200 rows at a time, each batch in a transaction of its own, through the same write
path as the request: field sensitivity, validation, the type's lifecycle hooks, and the create check
for each row as stored. A batch writes its events together just before it commits and runs
after-commit work (workflows, listeners, the change feed) once it has, as `POST /api/import/content`
does for its one batch. For a job that is once per 200 rows, not once at the end of the import.

Because batches commit one by one, a background import is not all or nothing. A row that is refused
is reported on the job and the rest are written, whatever `continueOnError` says.

### Reading the job

`GET /api/import/jobs/{id}` answers for the user who started the job, in its tenant:

| Field | Meaning |
| --- | --- |
| `state` | `Queued`, `Running`, `Completed`, `Failed` or `Stopped`. |
| `dataRows`, `skippedBlankRows` | Counted when the job started. |
| `created`, `failed`, `rowsDone` | Entries written, rows refused, and the two added. |
| `errors` | The first refused rows, each `{ "row": 7, "messages": [...] }`, with `row` the zero-based sheet row as analyze numbers it. At most `Import:MaxReportedErrors` (500) are listed. |
| `errorsTruncated` | True when more rows were refused than `errors` lists. `failed` is never cut. |
| `message` | Why the job `Failed` or was `Stopped`, or that a batch failed and it will try again. A fixed sentence, never an exception's text. |
| `startedAt`, `updatedAt`, `finishedAt` | `finishedAt` is null until the job is `Completed`, `Failed` or `Stopped`. |

An id that is unknown, not a guid, another user's or another tenant's answers the same 404. No
permission on the type is asked to read a job, so a user who lost the right to create still sees
that the job stopped and why. A finished job stays readable for 7 days (`Import:JobRetentionDays`).

### Rights, resuming and the sheet

- **Rights.** The start needs the create permission on the type, as the request does, and answers 403
  without it. The job asks again before every batch, reading everything from the database: the
  user, their roles and permission rules (not the cached answers a node holds for five minutes, so
  a revoke made on another node counts at once), the tenant and the branch. It stops (`Stopped`)
  when the starter is blocked or gone, no longer has create on the type, no longer holds the
  branch the request named, had their sessions ended after the job began (a password change or
  reset, an MFA change, a refresh token reuse), or when the tenant is no longer active. Rows
  already written stay, and the status says which. A removed content type fails the job.
- **Branch.** The branch the request named in `X-Branch-Id` is kept on the job, and every write of
  the job runs for it, so a branch scoped type, numbering and rules that name the branch see what
  the request would have shown them.
- **Rows that throw.** A hook, rule or formula that throws on one row is reported as that row's
  error, `This row could not be written (ExceptionType).`, with the type of the exception and none of its
  text, and the rest of the batch is written. A database error is not isolated: it fails the batch.
- **Resuming.** Each batch writes its rows and moves the job's cursor in one commit. A job that dies
  anywhere, a restart or a lost lease included, is queued again by the job queue and continues at the
  first row no committed batch covers. Every entry has an id derived from the job and its sheet row,
  so a row an earlier pass wrote is found and counted, not written again. A run lasts half of
  `Jobs:LeaseSeconds` and then queues itself again, so a long import does not depend on one lease.
- **Two nodes.** The request takes the sheet in the transaction that stores the job, so a second
  request on the same id answers 404. A batch takes a lock on the job and checks the cursor under it,
  so two nodes running one job cannot write the same batch. The sweep takes the same lock before it
  fails a job, so it cannot overwrite the cursor of a batch that is committing.
- **The sheet.** It is deleted in the commit of the job's last batch, or when the job fails or stops.
  A job that never finishes, because the queue gave up on it or never ran it, loses its sheet at the
  sweep after 24 hours from analyze, and the sweep marks that job `Failed`. A sheet a job holds is
  not evicted by newer analyses. Rows already written are kept in every case.

The queue retries a run that fails (a database error, a batch over `Import:MaxSeconds`) with its
own backoff, `Jobs:MaxAttempts` times, and the job says so in `message` meanwhile. On the last
attempt the job is finished as `Failed`, with a message that says the batch failed on each try, and
its sheet is deleted. The sweep still fails a job whose runs never came back at all, such as one
whose queue entry expired. See [background-jobs.md](background-jobs.md).

A run checks its time after each batch, so the first batch always starts, and it starts no further
batch once half of `Jobs:LeaseSeconds` has passed. A batch started just before that can take
`Import:MaxSeconds` more, so keep `Import:MaxSeconds` below half of the lease. A run the queue cancels
at the lease counts as a failed attempt, as a graceful restart does. A process that is killed is not
counted, because nothing writes the failure. The count starts again when a run queues the next one.

The largest import the test suite runs is 1,200 rows. Nothing has measured a 50,000 row import, so
`Import:MaxSheetRows` is a bound on what one sheet may ask of the database and not a throughput
figure.

## Response

`created`, `failed`, `dataRows`, `skippedBlankRows`, `dryRun` and `errors`, and `jobId` and `statusUrl`
in a 202. Each error's `row` is
the zero-based sheet row, so it matches the analyze grid. With `continueOnError` off and any bad
row the answer is 400 with the same body and nothing is written.

## Limits

Analyze applies the column check and caps row addresses at Excel's own 1,048,576, so a sheet with a cell far past those is refused there too. It also refuses a sheet that uses more than 50,000 rows, the header included, and keeps nothing of it; a trailing run of blank rows does not count. Nothing is truncated. Past a limit the request is refused and nothing is written.

| Limit | Default | Setting | Past it |
| --- | --- | --- | --- |
| Upload size | 10 MB | `Import:MaxUploadBytes` | 400 |
| Expanded size of an .xlsx | 8 MB | `Import:MaxExpandedBytes` | 400 |
| Data rows, in the request | 5000, and 500 for a kept sheet | `Import:MaxRecords`, `Import:InlineRows` | 400 for a file or a dry run. A kept sheet over the lower of the two goes to the background |
| Rows, in the background | 50000 | `Import:MaxSheetRows` | Analyze answers 400 and keeps nothing. A kept sheet over it at import answers 400 |
| Refused rows listed on a job | 500 | `Import:MaxReportedErrors` | The list stops, the count goes on |
| Finished jobs kept | 7 days | `Import:JobRetentionDays` | The sweep deletes the job |
| Columns, and row index of any cell | 256 columns, `Import:MaxRecords` plus the header row and 100 rows | `Import:MaxColumns`, `Import:MaxRecords` | 400, before the sheet is read |
| Run time | 120 seconds | `Import:MaxSeconds` | 408, rolled back |
| Kept files | 10 per user and tenant, 100 per tenant | `Import:MaxStoredSheets`, `Import:MaxStoredSheetsPerTenant` | The user's oldest is removed, or at the tenant limit no id is given |
| Kept bytes | 200 MiB per tenant, 1 GiB in all | `Import:MaxStoredSheetBytesPerTenant`, `Import:MaxStoredSheetBytes` | No id is given |

## Crash and repeat runs

An import in the request is one database transaction. A crash, a timeout or a dropped connection
midway commits nothing, so there is no half import to clean up. Rows are committed together at the
end. A background import commits per batch and resumes, as described above.

A second run creates the entries again. A file sent with the request is not remembered, and a kept
file is deleted in the transaction that commits its rows, so an id imports once. Run with `dryRun` first, and put
a uniqueness rule on the type if repeats must be refused; a row that repeats a unique value is
reported as a row error.

## Upgrading

The kept file lives in a new table, `mt_doc_import_stored_sheets`. A database that existed before
this release takes `migrations/6.0.0/import-stored-sheets.sql` with `db-migrate`, ahead of the deploy
so `db-assert` passes. The file also builds two indexes, one on the expiry and one on the owner and
the creation time. `rollback-import-stored-sheets.sql` drops the table and loses only files kept in the
last 24 hours. A host creates the table on its first start when its database role may, and
`db-assert` reports it missing until the file has run.

The background jobs live in a second table, `mt_doc_import_jobs`, from `migrations/6.0.0/import-jobs.sql`,
applied the same way. `rollback-import-jobs.sql` drops it and loses only the status of imports kept
for the retention window. No entry a job wrote is touched.

The module's HTTP contract number moves from 1 to 2, because analyze now refuses a sheet over 50,000
rows that it used to accept.
