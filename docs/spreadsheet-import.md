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
| How many | 10 kept files per user and tenant (`Import:MaxStoredSheets`). Analyzing an eleventh removes the oldest. |
| How big | A file over `Import:MaxUploadBytes` is previewed and gets no `sheetId`, since the import would refuse it. |
| When it is deleted | When a real run starts, whether it then creates rows or refuses them. A dry run, and a refusal before the write (a bad mapping, a header row outside the sheet, too many rows), keep it for the next try. |

An id that is unknown, not a guid, expired, another user's or another tenant's answers 404 with the
same body, so a caller cannot tell which of them it holds. The file is never returned by any route
and is not written to a log.

Importing by id is not safer against a repeat than importing the file twice. Two requests that name
the same id at the same moment can both run, as two uploads of one file can. Put a uniqueness rule on
the type if repeats must be refused.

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
| Kept files | 10 per user and tenant | `Import:MaxStoredSheets` | The oldest is removed |

## Crash and repeat runs

The import is one database transaction. A crash, a timeout or a dropped connection midway commits
nothing, so there is no half import to clean up. Rows are committed together at the end.

A second run creates the entries again. A file sent with the request is not remembered, and a kept
file is deleted when its real run starts, so an id imports once. Run with `dryRun` first, and put
a uniqueness rule on the type if repeats must be refused; a row that repeats a unique value is
reported as a row error.

## Upgrading

The kept file lives in a new table, `mt_doc_import_stored_sheets`. A database that existed before
this release takes `migrations/6.0.0/import-stored-sheets.sql` with `db-migrate`, ahead of the deploy
so `db-assert` passes. `rollback-import-stored-sheets.sql` drops it and loses only files kept in the
last 24 hours. A host creates the table on its first start when its database role may, and
`db-assert` reports it missing until the file has run.

## Not covered yet

The import still runs inside the request. Sheets past the row limit run as several imports of split
files, not as background work with progress.
