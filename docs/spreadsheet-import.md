# Spreadsheet import

`POST /api/import/analyze` previews at most 500 rows and keeps the file for 24 hours.
`POST /api/import/spreadsheet` imports the whole file, sent again or named by the id analyze returned.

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
| `dryRun` | `true` checks every row and writes nothing. |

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

## Response

`created`, `failed`, `dataRows`, `skippedBlankRows`, `dryRun` and `errors`. Each error's `row` is
the zero-based sheet row, so it matches the analyze grid. With `continueOnError` off and any bad
row the answer is 400 with the same body and nothing is written.

## Limits

Analyze applies the column check and caps row addresses at Excel's own 1,048,576, so a sheet with a cell far past those is refused there too; it accepts every sheet it accepted before. Nothing is truncated. Past a limit the request is refused and nothing is written.

| Limit | Default | Setting | Past it |
| --- | --- | --- | --- |
| Upload size | 10 MB | `Import:MaxUploadBytes` | 400 |
| Expanded size of an .xlsx | 8 MB | `Import:MaxExpandedBytes` | 400 |
| Data rows | 5000 | `Import:MaxRecords` | 400 |
| Columns, and row index of any cell | 256 columns, `Import:MaxRecords` plus the header row and 100 rows | `Import:MaxColumns`, `Import:MaxRecords` | 400, before the sheet is read |
| Run time | 120 seconds | `Import:MaxSeconds` | 408, rolled back |
| Kept files | 10 per user and tenant, 100 per tenant | `Import:MaxStoredSheets`, `Import:MaxStoredSheetsPerTenant` | The user's oldest is removed, or at the tenant limit no id is given |

## Crash and repeat runs

The import is one database transaction. A crash, a timeout or a dropped connection midway commits
nothing, so there is no half import to clean up. Rows are committed together at the end.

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

## Not covered yet

The import still runs inside the request. Sheets past the row limit run as several imports of split
files, not as background work with progress.
