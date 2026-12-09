using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Import.Features.BulkCreate;
using FastEndpoints;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Talaan;
using barakoCMS.Modules;

namespace BarakoCMS.Import.Features.ImportSheet;

/// <summary>
/// POST /api/import/spreadsheet. Takes an .xlsx/CSV, or the <c>sheetId</c> analyze returned for one,
/// with the header row, content type and column mapping, and creates an entry from every data row,
/// not only the 500 analyze previews.
/// </summary>
/// <remarks>
/// Authorised like the bulk create: the target content type's own create permission, checked for
/// the type and again for each row as stored. One request, one transaction. Bounded by the upload
/// size, the expanded size, <see cref="ImportLimits.MaxRecords"/> data rows and
/// <see cref="ImportLimits.MaxSeconds"/>; past any of them the answer is a refusal and nothing is
/// written. A crash or timeout midway rolls the transaction back, so there is no half import. A
/// second run creates the entries again, so use <c>dryRun</c> first; a uniqueness rule on the type
/// refuses the repeats.
///
/// A kept sheet (<c>sheetId</c>) goes through the same limits, checks and permission as a file, and
/// only the user who analyzed it can use it. It is deleted when a real run starts, so a crash
/// midway cannot leave a file that imports twice. A dry run and a refusal before the write, such as
/// a bad mapping, leave it for the next try. A file sent with the request is used as it always was,
/// and a <c>sheetId</c> sent beside it is ignored.
///
/// A kept sheet with more than <see cref="ImportLimits.InlineRowsKey"/> data rows, and no dry run,
/// is imported in the background instead: the request validates the mapping, hands the sheet to an
/// <see cref="ImportJob"/> and answers 202 with its id, and the job writes in batches. The same limits
/// apply, except that the row limit is <see cref="ImportLimits.MaxSheetRowsKey"/> and not
/// <see cref="ImportLimits.MaxRecordsKey"/>. A background import is not all or nothing, since its
/// batches commit one by one: a refused row is reported on the job and the rest are written.
/// </remarks>
internal sealed class Endpoint(
    IDocumentSession session,
    IPermissionResolver permissions,
    IContentBatchRunner runner,
    IConfiguration configuration,
    TimeProvider clock,
    IEventEnvelopeContext envelope) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/import/spreadsheet");
        AllowFileUploads();
        Description(b => b.Produces<Response>(StatusCodes.Status202Accepted));
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!User.TryGetUserId(out var userId)
            || await session.LoadAsync<User>(userId, ct) is not { } user)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(req.ContentType))
        {
            await RefuseAsync("ContentType is required.", ct);
            return;
        }

        if (!await permissions.CanPerformActionAsync(user, req.ContentType, "create", null, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var lowered = req.ContentType.ToLower();
        var definition = await session.Query<ContentTypeDefinition>()
            .FirstOrDefaultAsync(d => d.Name.ToLower() == lowered, ct);
        if (definition is null)
        {
            await RefuseAsync($"There is no content type named {req.ContentType}.", ct);
            return;
        }

        if (!TryReadStatus(req.Status, out var status))
        {
            await RefuseAsync(
                $"Status must be one of {string.Join(", ", Enum.GetNames<ContentStatus>())}, and is {req.Status}.", ct);
            return;
        }

        var source = await ReadSheetAsync(req, user, ct);
        if (source is null)
            return;

        if (source.Kept is not null && !req.DryRun
            && await StartInBackgroundAsync(req, user, definition, status, source.Sheet, source.Kept, ct))
            return;

        var plan = Plan(req, definition, source.Sheet);
        if (plan is null)
        {
            await Send.ErrorsAsync(400, ct);
            return;
        }

        await RunAsync(req, user, definition, plan, status, source.Kept, ct);
    }

    private async Task RunAsync(
        Request req, User user, ContentTypeDefinition definition, SheetPlan plan,
        ContentStatus status, StoredSheet? kept, CancellationToken ct)
    {
        // A real run on a kept sheet takes the file inside the batch's transaction. It is gone when
        // the rows commit and back when they do not, and a second run on the same id waits for this
        // one and then finds nothing, so the file imports once.
        Func<IDocumentSession, CancellationToken, Task<bool>>? claim = kept is not null && !req.DryRun
            ? (batchSession, token) => SheetKeeper.ClaimAsync(batchSession, kept.Id, token)
            : null;

        var loopLimit = TimeSpan.FromSeconds(ImportLimits.MaxSeconds(configuration));

        BatchResult result;
        try
        {
            result = await RecordBatchWriter.WriteAsync(
                runner, permissions, user, definition, definition.Name, status, plan.Records, plan.RowNumbers,
                req.ContinueOnError, req.DryRun, loopLimit, HttpContext, ct, claim);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await Send.ResponseAsync(new Response(), 408, ct);
            return;
        }

        if (!result.Claimed)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var response = new Response
        {
            Created = result.Created,
            Failed = result.Errors.Count,
            DataRows = plan.Records.Count,
            SkippedBlankRows = plan.SkippedBlank,
            DryRun = req.DryRun,
            Errors = result.Errors,
        };

        // A refused all-or-nothing batch is a 400 carrying the row errors, the same as the bulk create.
        var refused = result.Errors.Count > 0 && !req.ContinueOnError;
        await Send.ResponseAsync(response, refused ? 400 : 200, ct);
    }

    /// <summary>The parsed sheet, and the kept sheet it came from when it was imported by id.</summary>
    private sealed record SheetSource(SheetData Sheet, StoredSheet? Kept);

    private async Task<SheetSource?> ReadSheetAsync(Request req, User user, CancellationToken ct)
    {
        var file = Files.Count > 0 ? Files[0] : null;
        if (file is null && !string.IsNullOrWhiteSpace(req.SheetId))
            return await ReadKeptSheetAsync(req, user, ct);

        if (file is null || file.Length == 0)
        {
            await RefuseAsync("An .xlsx or CSV file is required.", ct);
            return null;
        }

        if (!await WithinUploadLimitAsync(file.Length, ct))
            return null;

        var sheet = await SpreadsheetUpload.ReadAsync(
            file, configuration, GuardFor(req, kept: false), message => RefuseAsync(message, ct), ct);
        return sheet is null ? null : new SheetSource(sheet, null);
    }

    /// <summary>
    /// The caller's own kept sheet, read again under every limit the upload route applies. An id that
    /// is not theirs, is another tenant's, has expired or never existed answers one 404 and nothing else.
    /// </summary>
    private async Task<SheetSource?> ReadKeptSheetAsync(Request req, User user, CancellationToken ct)
    {
        var kept = await SheetKeeper.FindAsync(session, req.SheetId, user.Id, clock.GetUtcNow(), ct);
        if (kept is null)
        {
            await Send.NotFoundAsync(ct);
            return null;
        }

        if (!await WithinUploadLimitAsync(kept.Content.Length, ct))
            return null;

        var sheet = await SpreadsheetUpload.ReadKeptAsync(
            kept.Content, kept.FileName, configuration, GuardFor(req, kept: true), message => RefuseAsync(message, ct));
        return sheet is null ? null : new SheetSource(sheet, kept);
    }

    private async Task<bool> WithinUploadLimitAsync(long length, CancellationToken ct)
    {
        var maxUpload = ImportLimits.MaxUploadBytes(configuration);
        if (length <= maxUpload)
            return true;

        await RefuseAsync(
            $"That file is {length / 1024 / 1024} MB, over the {maxUpload / 1024 / 1024} MB "
          + $"this instance will import. Split it, or raise {ImportLimits.MaxUploadBytesKey}.", ct);
        return false;
    }

    private Func<Stream, string?> GuardFor(Request req, bool kept) =>
        buffer => SpreadsheetGuard.Check(
            buffer, SpreadsheetLimits.MaxColumns(configuration),
            SheetRows.RowIndexLimit(configuration, req.HeaderRow, kept), SheetRows.RowSetting(configuration, kept));

    /// <summary>
    /// Hands a large kept sheet to a background job and answers 202, or answers nothing and returns
    /// false when the sheet is small enough to import here. Returns true when it answered, a refusal included.
    /// </summary>
    /// <remarks>
    /// A mapping or header the sheet does not fit is left to the inline path, which refuses it the
    /// way it always did, so the job only ever starts from a request that would have been accepted.
    /// </remarks>
    private async Task<bool> StartInBackgroundAsync(
        Request req, User user, ContentTypeDefinition definition, ContentStatus status, SheetData sheet,
        StoredSheet kept, CancellationToken ct)
    {
        var mapping = SheetRows.ReadMapping(req.Mapping, definition, sheet.ColumnCount, out _);
        if (mapping is null || SheetRows.HeaderProblem(req.HeaderRow, sheet) is not null)
            return false;

        var (data, blank) = SheetRows.Count(sheet, req.HeaderRow, mapping);
        if (data <= Math.Min(ImportLimits.InlineRows(configuration), ImportLimits.MaxRecords(configuration)))
            return false;

        var maxRows = ImportLimits.MaxSheetRows(configuration);
        if (data > maxRows)
        {
            await RefuseAsync(
                $"One import may create at most {maxRows} entries and this sheet holds {data}. "
              + $"Nothing was written. Split the file, or raise {ImportLimits.MaxSheetRowsKey}.", ct);
            return true;
        }

        var now = clock.GetUtcNow();
        var job = new ImportJob
        {
            Id = Guid.NewGuid(), OwnerUserId = user.Id, ContentType = definition.Name, SheetId = kept.Id,
            HeaderRow = req.HeaderRow, Mapping = req.Mapping, Status = status, DataRows = data,
            SkippedBlankRows = blank, NextRow = req.HeaderRow + 1, CreatedAt = now, UpdatedAt = now,
            BranchId = envelope.BranchId, BranchCode = envelope.BranchCode,
        };

        // A second request on the same id finds the sheet already taken, so one job reads it.
        if (!await ImportRunner.StartAsync(session, job, ct))
        {
            await Send.NotFoundAsync(ct);
            return true;
        }

        HttpContext.Response.Headers.Location = $"/api/import/jobs/{job.Id}";
        await Send.ResponseAsync(new Response
        {
            DataRows = data, SkippedBlankRows = blank, JobId = job.Id, StatusUrl = $"/api/import/jobs/{job.Id}",
        }, StatusCodes.Status202Accepted, ct);
        return true;
    }

    /// <summary>The mapped data rows, ready to write, or null after answering 400.</summary>
    private SheetPlan? Plan(Request req, ContentTypeDefinition definition, SheetData sheet)
    {
        var mapping = SheetRows.ReadMapping(req.Mapping, definition, sheet.ColumnCount, out var problem);
        if (mapping is null)
        {
            AddError(problem!);
            return null;
        }

        if (SheetRows.HeaderProblem(req.HeaderRow, sheet) is { } headerProblem)
        {
            AddError(headerProblem);
            return null;
        }

        var maxRecords = ImportLimits.MaxRecords(configuration);
        var records = new List<Dictionary<string, object>>();
        var rowNumbers = new List<int>();
        var skipped = 0;

        for (var r = req.HeaderRow + 1; r < sheet.RowCount; r++)
        {
            var record = SheetRows.ReadRow(sheet, r, mapping);
            if (record.Count == 0)
            {
                skipped++;
                continue;
            }

            if (records.Count == maxRecords)
            {
                AddError(
                    $"One import may create at most {maxRecords} entries and this sheet holds more. "
                  + $"Nothing was written. Split the file, or raise {ImportLimits.MaxRecordsKey}.");
                return null;
            }

            records.Add(record);
            rowNumbers.Add(r);
        }

        if (records.Count == 0)
        {
            AddError("There are no data rows below the header.");
            return null;
        }

        return new SheetPlan(records, rowNumbers, skipped);
    }

    private static bool TryReadStatus(string text, out ContentStatus status)
    {
        status = ContentStatus.Published;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var name = Enum.GetNames<ContentStatus>()
            .FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase));
        if (name is null)
            return false;

        status = Enum.Parse<ContentStatus>(name);
        return true;
    }

    private sealed record SheetPlan(
        List<Dictionary<string, object>> Records, List<int> RowNumbers, int SkippedBlank);

    private async Task RefuseAsync(string message, CancellationToken ct)
    {
        AddError(message);
        await Send.ErrorsAsync(400, ct);
    }
}
